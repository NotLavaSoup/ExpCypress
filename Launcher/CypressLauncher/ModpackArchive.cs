#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CypressLauncher;

internal sealed class ModpackListedMod
{
	public string RequestedPath { get; init; } = "";
	public string ArchivePath { get; init; } = "";
	public string RelativePath { get; init; } = "";
	public string FileName { get; init; } = "";
	public int Priority { get; init; }
}

internal sealed class ModpackArchiveContents
{
	public List<ModpackListedMod> ModsHighToLow { get; } = new();
	public bool UsedLegacyListFallback { get; set; }
}

/// <summary>
/// Minimal ZIP reader for modpack archives. It decodes legacy GBK filenames
/// (the format used by the bundled ServerModPack example), extracts only the
/// fbmod files referenced by List.json, and verifies sizes and CRCs.
/// </summary>
internal static class ModpackArchive
{
	private const long MaxListJsonBytes = 1024 * 1024;
	private const long MaxEntryBytes = 2L * 1024 * 1024 * 1024;
	private const long MaxExtractBytes = 3L * 1024 * 1024 * 1024;
	private const int MaxEntries = 512;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] multiByteStr, int cbMultiByte, char[]? wideCharStr, int cchWideChar);

	private sealed class Entry
	{
		public string Name { get; init; } = "";
		public bool IsDirectory { get; init; }
		public ushort Method { get; init; }
		public uint Crc32 { get; init; }
		public long CompressedSize { get; init; }
		public long UncompressedSize { get; init; }
		public long LocalHeaderOffset { get; init; }
	}

	private sealed class LimitedStream : Stream
	{
		private readonly Stream _base;
		private readonly long _start;
		private readonly long _length;
		private long _position;

		public LimitedStream(Stream baseStream, long start, long length)
		{
			_base = baseStream;
			_start = start;
			_length = length;
		}

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => _length;
		public override long Position { get => _position; set => throw new NotSupportedException(); }

		public override int Read(byte[] buffer, int offset, int count)
		{
			long remaining = _length - _position;
			if (remaining <= 0) return 0;
			int toRead = (int)Math.Min(count, remaining);
			_base.Position = _start + _position;
			int read = _base.Read(buffer, offset, toRead);
			_position += read;
			return read;
		}

		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}

	private static readonly uint[] s_crcTable = BuildCrcTable();

	private static uint[] BuildCrcTable()
	{
		uint[] table = new uint[256];
		for (uint i = 0; i < 256; i++)
		{
			uint c = i;
			for (int k = 0; k < 8; k++)
				c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
			table[i] = c;
		}
		return table;
	}

	private static uint UpdateCrc(uint crc, byte[] data, int count)
	{
		for (int i = 0; i < count; i++)
			crc = s_crcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
		return crc;
	}

	public static ModpackArchiveContents Extract(string zipPath, string extractRoot, Action<string, double, bool>? onProgress, CancellationToken ct)
	{
		using FileStream fs = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
		List<Entry> entries = ReadCentralDirectory(fs);

		List<Entry> lists = entries.Where(e => !e.IsDirectory && FileNameOf(e.Name).Equals("List.json", StringComparison.OrdinalIgnoreCase)).ToList();
		if (lists.Count == 0)
			throw new InvalidDataException("The modpack does not contain List.json. A List.json file describing the mod load order is required.");
		Entry listEntry;
		if (lists.Count == 1)
		{
			listEntry = lists[0];
		}
		else
		{
			List<Entry> rootLists = lists.Where(e => !e.Name.Contains('/')).ToList();
			if (rootLists.Count != 1)
				throw new InvalidDataException("The modpack contains multiple List.json files. Keep exactly one.");
			listEntry = rootLists[0];
		}

		if (listEntry.UncompressedSize > MaxListJsonBytes)
			throw new InvalidDataException("List.json is too large.");

		byte[] listBytes = ReadEntryBytes(fs, listEntry, MaxListJsonBytes, ct);
		string listText = DecodeText(listBytes);
		JToken? root = null;
		bool parsedJson = false;
		try
		{
			root = JToken.Parse(listText, new JsonLoadSettings
			{
				CommentHandling = CommentHandling.Ignore,
				LineInfoHandling = LineInfoHandling.Ignore
			});
			parsedJson = true;
		}
		catch (JsonException ex)
		{
			if (!IsCommentOnlyList(listText))
				throw new InvalidDataException("List.json is not valid JSON: " + ex.Message);
		}

		List<(string Requested, int? Priority, int Index)> requestedItems = new();
		bool usedLegacyFallback = false;
		if (parsedJson)
		{
			JArray? modsArray = root as JArray;
			if (modsArray == null && root is JObject rootObj)
			{
				JProperty? modsProp = rootObj.Properties().FirstOrDefault(p => p.Name.Equals("mods", StringComparison.OrdinalIgnoreCase));
				modsArray = modsProp?.Value as JArray;
			}
			if (modsArray == null)
				throw new InvalidDataException("List.json must be an array of mods or an object with a \"mods\" array.");

			int index = 0;
			foreach (JToken item in modsArray)
			{
				index++;
				string? requested = null;
				bool enabled = true;
				int? priority = null;
				if (item.Type == JTokenType.String)
				{
					requested = (string?)item;
				}
				else if (item is JObject obj)
				{
					JToken? fileToken = GetPropertyIgnoreCase(obj, "file") ?? GetPropertyIgnoreCase(obj, "filename") ?? GetPropertyIgnoreCase(obj, "path");
					requested = (string?)fileToken;
					JToken? enabledToken = GetPropertyIgnoreCase(obj, "enabled");
					if (enabledToken != null)
						enabled = ParseBool(enabledToken, true);
					JToken? disabledToken = GetPropertyIgnoreCase(obj, "disabled");
					if (disabledToken != null && ParseBool(disabledToken, false))
						enabled = false;
					JToken? priorityToken = GetPropertyIgnoreCase(obj, "priority");
					JToken? rankToken = GetPropertyIgnoreCase(obj, "rank");
					if (priorityToken != null && rankToken != null)
						throw new InvalidDataException($"List.json entry #{index} specifies both \"priority\" and \"rank\"; use only one.");
					JToken? priorityValue = priorityToken ?? rankToken;
					if (priorityValue != null)
						priority = ParsePriority(priorityValue, index, priorityToken != null ? "priority" : "rank");
				}
				else
				{
					throw new InvalidDataException($"List.json entry #{index} must be a filename string or an object.");
				}
				if (!enabled) continue;
				if (string.IsNullOrWhiteSpace(requested))
					throw new InvalidDataException($"List.json entry #{index} is missing its mod filename.");
				requestedItems.Add((requested!, priority, index));
			}
		}
		else
		{
			usedLegacyFallback = true;
			int index = 0;
			foreach (string requested in ParseLegacyCommentOrder(listText, entries))
			{
				index++;
				requestedItems.Add((requested, null, index));
			}
			if (requestedItems.Count == 0)
				throw new InvalidDataException("List.json is not valid JSON and does not reference any mods.");
		}

		List<(string Requested, int Priority, int Index)> orderedItems = requestedItems
			.Select(i => (i.Requested, Priority: i.Priority ?? i.Index, i.Index))
			.OrderBy(i => i.Priority)
			.ThenBy(i => i.Index)
			.ToList();

		Dictionary<string, Entry> modEntries = new(StringComparer.OrdinalIgnoreCase);
		foreach (Entry entry in entries)
		{
			if (entry.IsDirectory) continue;
			if (IsModExtension(entry.Name))
				modEntries[entry.Name] = entry;
		}
		Dictionary<string, List<Entry>> byBaseName = modEntries.Values
			.GroupBy(e => FileNameOf(e.Name), StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

		string listDir = listEntry.Name.Contains('/') ? listEntry.Name[..listEntry.Name.LastIndexOf('/')] : "";
		ModpackArchiveContents contents = new();
		contents.UsedLegacyListFallback = usedLegacyFallback;
		HashSet<string> usedEntries = new(StringComparer.OrdinalIgnoreCase);
		foreach ((string requested, int priority, int entryIndex) in orderedItems)
		{
			ct.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(requested))
				throw new InvalidDataException($"List.json entry #{entryIndex} is missing its mod filename.");

			string normalized = NormalizeListedPath(requested);
			if (!IsModExtension(normalized))
				throw new InvalidDataException($"List.json entry #{entryIndex} is not an .fbmod or .fbcollection file: {requested}");

			Entry? found = null;
			if (modEntries.TryGetValue(normalized, out Entry? direct))
				found = direct;
			else if (!string.IsNullOrEmpty(listDir) && modEntries.TryGetValue(listDir + "/" + normalized, out Entry? relativeToPack))
				found = relativeToPack;
			else
			{
				string baseName = FileNameOf(normalized);
				if (byBaseName.TryGetValue(baseName, out List<Entry>? matches))
				{
					if (matches.Count == 1)
						found = matches[0];
					else
						throw new InvalidDataException($"List.json entry \"{requested}\" is ambiguous: multiple mods have that filename.");
				}
			}

			if (found == null)
				throw new InvalidDataException($"List.json references a mod that is not in the archive: {requested}");
			if (!usedEntries.Add(found.Name))
				throw new InvalidDataException($"List.json lists the same mod more than once: {requested}");

			if (found.UncompressedSize > MaxEntryBytes)
				throw new InvalidDataException($"Mod file is too large: {FileNameOf(found.Name)}");
			if (found.UncompressedSize > 20L * 1024 * 1024 && found.CompressedSize > 0 && found.UncompressedSize / found.CompressedSize > 200)
				throw new InvalidDataException($"Mod file has a suspicious compression ratio: {FileNameOf(found.Name)}");

			contents.ModsHighToLow.Add(new ModpackListedMod
			{
				RequestedPath = requested!,
				ArchivePath = found.Name,
				RelativePath = found.Name,
				FileName = FileNameOf(found.Name),
				Priority = priority
			});
		}

		if (contents.ModsHighToLow.Count == 0)
			throw new InvalidDataException("List.json does not enable any mods.");

		long totalDeclared = contents.ModsHighToLow.Sum(m => modEntries[m.ArchivePath].UncompressedSize);
		if (totalDeclared > MaxExtractBytes)
			throw new InvalidDataException("The modpack is too large to install (over 3 GB of mods).");

		string rootFull = Path.GetFullPath(extractRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		Directory.CreateDirectory(rootFull);
		long totalWritten = 0;
		double lastReported = -1;
		for (int i = 0; i < contents.ModsHighToLow.Count; i++)
		{
			ModpackListedMod mod = contents.ModsHighToLow[i];
			Entry entry = modEntries[mod.ArchivePath];
			string destination = Path.GetFullPath(Path.Combine(rootFull, mod.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
			if (!destination.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException("Mod path escapes the extraction directory.");
			string? destinationDir = Path.GetDirectoryName(destination);
			if (!string.IsNullOrEmpty(destinationDir))
				Directory.CreateDirectory(destinationDir);

			long written = ExtractEntryToFile(fs, entry, destination, MaxEntryBytes, ct);
			totalWritten += written;
			double percent = contents.ModsHighToLow.Count == 0 ? 100 : (double)(i + 1) / contents.ModsHighToLow.Count * 100.0;
			if (percent - lastReported >= 1 || i == contents.ModsHighToLow.Count - 1)
			{
				lastReported = percent;
				onProgress?.Invoke("Extracting modpack", percent, false);
			}
		}

		if (totalWritten > MaxExtractBytes)
			throw new InvalidDataException("The modpack is too large to install (over 3 GB of mods).");
		return contents;
	}

	private static List<Entry> ReadCentralDirectory(FileStream fs)
	{
		long fileLength = fs.Length;
		if (fileLength < 22)
			throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");
		int tailLength = (int)Math.Min(fileLength, 65557);
		byte[] tail = new byte[tailLength];
		fs.Position = fileLength - tailLength;
		fs.ReadExactly(tail, 0, tailLength);
		int eocd = -1;
		for (int i = tailLength - 22; i >= 0; i--)
		{
			if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
			{
				eocd = i;
				break;
			}
		}
		if (eocd < 0)
			throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");

		ushort diskNumber = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 4));
		ushort cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 6));
		ushort entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 8));
		ushort totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
		uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
		uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
		ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 20));
		if (eocd + 22 + commentLength > tailLength)
			throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");
		if (diskNumber != 0 || cdDisk != 0 || entriesOnDisk != totalEntries)
			throw new InvalidDataException("Multi-volume ZIP archives are not supported.");
		if (totalEntries == 0xFFFF || cdSize == uint.MaxValue || cdOffset == uint.MaxValue)
			throw new InvalidDataException("ZIP64 modpack archives are not supported.");
		if (totalEntries == 0 || totalEntries > MaxEntries)
			throw new InvalidDataException(totalEntries == 0 ? "The modpack archive is empty." : "The modpack archive contains too many files.");
		if ((long)cdOffset + cdSize > fileLength)
			throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");

		byte[] cd = new byte[(int)cdSize];
		fs.Position = cdOffset;
		fs.ReadExactly(cd, 0, cd.Length);
		List<Entry> entries = new();
		HashSet<string> fileNames = new(StringComparer.OrdinalIgnoreCase);
		int p = 0;
		for (int i = 0; i < totalEntries; i++)
		{
			if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != 0x02014b50)
				throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");
			ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 8));
			ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 10));
			uint crc = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 16));
			uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20));
			uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24));
			ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28));
			ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30));
			ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32));
			uint localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42));
			p += 46;
			if (p + nameLen + extraLen + commentLen > cd.Length)
				throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");
			byte[] nameBytes = cd.AsSpan(p, nameLen).ToArray();
			p += nameLen + extraLen + commentLen;

			if ((flags & 0x0001) != 0 || (flags & 0x0040) != 0)
				throw new InvalidDataException("Encrypted ZIP entries are not supported.");
			if (method != 0 && method != 8)
				throw new InvalidDataException("Unsupported ZIP compression method in modpack.");
			if (compSize == uint.MaxValue || uncompSize == uint.MaxValue || localOffset == uint.MaxValue)
				throw new InvalidDataException("ZIP64 modpack archives are not supported.");

			string decoded = DecodeName(nameBytes, flags);
			string raw = decoded.Replace('\\', '/');
			bool isDirectory = raw.EndsWith('/');
			if (isDirectory && raw.Trim('/').Length == 0)
				continue;
			string normalized = NormalizeArchivePath(raw.TrimEnd('/'));
			if (normalized.Length == 0)
				continue;
			if (!isDirectory && !fileNames.Add(normalized))
				throw new InvalidDataException($"The modpack contains duplicate file entries: {normalized}");

			entries.Add(new Entry
			{
				Name = normalized,
				IsDirectory = isDirectory,
				Method = method,
				Crc32 = crc,
				CompressedSize = compSize,
				UncompressedSize = uncompSize,
				LocalHeaderOffset = localOffset
			});
		}
		if (p > cd.Length)
			throw new InvalidDataException("The downloaded file is not a valid ZIP archive.");
		return entries;
	}

	private static Stream OpenEntryStream(FileStream fs, Entry entry)
	{
		if (entry.LocalHeaderOffset < 0 || entry.LocalHeaderOffset + 30 > fs.Length)
			throw new InvalidDataException($"Invalid local header in modpack entry: {entry.Name}");
		byte[] header = new byte[30];
		fs.Position = entry.LocalHeaderOffset;
		fs.ReadExactly(header, 0, header.Length);
		if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0)) != 0x04034b50)
			throw new InvalidDataException($"Invalid local header in modpack entry: {entry.Name}");
		ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));
		ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
		long dataStart = entry.LocalHeaderOffset + 30L + nameLen + extraLen;
		if (dataStart < 0 || dataStart + entry.CompressedSize > fs.Length)
			throw new InvalidDataException($"Modpack entry is truncated: {entry.Name}");
		LimitedStream limited = new(fs, dataStart, entry.CompressedSize);
		return entry.Method == 8 ? new DeflateStream(limited, CompressionMode.Decompress, leaveOpen: true) : limited;
	}

	private static byte[] ReadEntryBytes(FileStream fs, Entry entry, long maxBytes, CancellationToken ct)
	{
		if (entry.UncompressedSize > maxBytes)
			throw new InvalidDataException($"Archive entry is too large: {entry.Name}");
		using Stream stream = OpenEntryStream(fs, entry);
		using MemoryStream output = new();
		byte[] buffer = new byte[81920];
		uint crc = 0xFFFFFFFF;
		long written = 0;
		while (true)
		{
			ct.ThrowIfCancellationRequested();
			int read = stream.Read(buffer, 0, buffer.Length);
			if (read <= 0) break;
			written += read;
			if (written > maxBytes || written > entry.UncompressedSize)
				throw new InvalidDataException($"Archive entry is larger than declared: {entry.Name}");
			crc = UpdateCrc(crc, buffer, read);
			output.Write(buffer, 0, read);
		}
		crc ^= 0xFFFFFFFF;
		if (written != entry.UncompressedSize)
			throw new InvalidDataException($"Archive entry size mismatch: {entry.Name}");
		if (crc != entry.Crc32)
			throw new InvalidDataException($"Archive entry failed its CRC check: {entry.Name}");
		return output.ToArray();
	}

	private static long ExtractEntryToFile(FileStream fs, Entry entry, string destination, long maxBytes, CancellationToken ct)
	{
		if (entry.UncompressedSize > maxBytes)
			throw new InvalidDataException($"Mod file is too large: {entry.Name}");
		using Stream stream = OpenEntryStream(fs, entry);
		using FileStream output = new(destination, FileMode.Create, FileAccess.Write, FileShare.None, 131072);
		byte[] buffer = new byte[131072];
		uint crc = 0xFFFFFFFF;
		long written = 0;
		try
		{
			while (true)
			{
				ct.ThrowIfCancellationRequested();
				int read = stream.Read(buffer, 0, buffer.Length);
				if (read <= 0) break;
				written += read;
				if (written > maxBytes || written > entry.UncompressedSize)
					throw new InvalidDataException($"Mod file is larger than declared: {entry.Name}");
				crc = UpdateCrc(crc, buffer, read);
				output.Write(buffer, 0, read);
			}
			output.Flush();
			crc ^= 0xFFFFFFFF;
			if (written != entry.UncompressedSize)
				throw new InvalidDataException($"Mod file size mismatch: {entry.Name}");
			if (crc != entry.Crc32)
				throw new InvalidDataException($"Mod file failed its CRC check: {entry.Name}");
			return written;
		}
		catch
		{
			try { output.Dispose(); } catch { }
			try { if (File.Exists(destination)) File.Delete(destination); } catch { }
			throw;
		}
	}

	private static bool IsModExtension(string name)
	{
		return name.EndsWith(".fbmod", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".fbcollection", StringComparison.OrdinalIgnoreCase);
	}

	private static string FileNameOf(string path)
	{
		int slash = path.LastIndexOf('/');
		return slash < 0 ? path : path[(slash + 1)..];
	}

	private static string NormalizeArchivePath(string raw)
	{
		if (string.IsNullOrEmpty(raw))
			return "";
		if (raw.StartsWith('/'))
			throw new InvalidDataException("The modpack contains an absolute file path.");
		string[] segments = raw.Split('/');
		List<string> clean = new(segments.Length);
		foreach (string segment in segments)
		{
			if (segment.Length == 0 || segment == ".")
				continue;
			ValidatePathSegment(segment);
			clean.Add(segment);
		}
		if (clean.Count == 0)
			throw new InvalidDataException("The modpack contains an invalid file path.");
		return string.Join('/', clean);
	}

	private static string NormalizeListedPath(string raw)
	{
		string normalized = raw.Trim().Replace('\\', '/');
		while (normalized.StartsWith("./", StringComparison.Ordinal))
			normalized = normalized[2..];
		if (normalized.StartsWith('/') || normalized.Contains(':'))
			throw new InvalidDataException($"List.json contains an absolute mod path: {raw}");
		string[] segments = normalized.Split('/');
		List<string> clean = new(segments.Length);
		foreach (string segment in segments)
		{
			if (segment.Length == 0 || segment == ".")
				continue;
			if (segment == "..")
				throw new InvalidDataException($"List.json contains a path traversal entry: {raw}");
			ValidatePathSegment(segment);
			clean.Add(segment);
		}
		if (clean.Count == 0)
			throw new InvalidDataException("List.json contains an empty mod path.");
		return string.Join('/', clean);
	}

	private static void ValidatePathSegment(string segment)
	{
		if (segment == "." || segment == "..")
			throw new InvalidDataException("The modpack contains a path traversal entry.");
		if (segment.EndsWith('.') || segment.EndsWith(' '))
			throw new InvalidDataException($"The modpack contains an invalid file name: {segment}");
		if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Any(c => c < 32))
			throw new InvalidDataException($"The modpack contains an invalid file name: {segment}");
		string stem = segment.Split('.')[0].Trim().ToUpperInvariant();
		if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] >= '1' && stem[3] <= '9'))
			throw new InvalidDataException($"The modpack contains a reserved Windows file name: {segment}");
	}

	private static bool IsCommentOnlyList(string text)
	{
		bool any = false;
		foreach (string rawLine in text.Split('\n'))
		{
			string line = rawLine.Trim().TrimStart('\uFEFF');
			if (line.Length == 0) continue;
			if (!line.StartsWith("//", StringComparison.Ordinal)) return false;
			any = true;
		}
		return any;
	}

	/// <summary>
	/// Backwards compatibility for the original example List.json, which contained
	/// only // comments describing the intended load order. Mods mentioned in the
	/// comment lines are taken in order; any unmentioned mods are appended by name.
	/// </summary>
	private static List<string> ParseLegacyCommentOrder(string text, List<Entry> entries)
	{
		List<Entry> modEntries = entries
			.Where(e => !e.IsDirectory && IsModExtension(e.Name))
			.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
			.ToList();
		List<string> ordered = new();
		if (modEntries.Count == 0) return ordered;
		HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
		foreach (string rawLine in text.Split('\n'))
		{
			string line = rawLine.Trim().TrimStart('\uFEFF');
			if (!line.StartsWith("//", StringComparison.Ordinal)) continue;
			line = line[2..].Trim();
			int trailingComment = line.IndexOf("//", StringComparison.Ordinal);
			if (trailingComment >= 0) line = line[..trailingComment].Trim();
			line = Regex.Replace(line, @"^\d+[\.\)]\s*", "");
			if (line.Length == 0) continue;
			Match fileMatch = Regex.Match(line, @"([^\s]+?\.(?:fbmod|fbcollection))", RegexOptions.IgnoreCase);
			string candidate = fileMatch.Success ? fileMatch.Groups[1].Value : line.Trim();
			if (candidate.Length == 0) continue;

			List<Entry> exact = modEntries.Where(e =>
				FileNameOf(e.Name).Equals(candidate, StringComparison.OrdinalIgnoreCase)
				|| e.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)).ToList();
			Entry? found = exact.Count == 1 ? exact[0] : null;
			if (found == null && exact.Count == 0)
			{
				string fragment = Path.GetFileNameWithoutExtension(candidate).Trim().TrimEnd('.', ' ');
				if (fragment.Length >= 4)
				{
					List<Entry> suffixMatches = modEntries.Where(e =>
					{
						string stem = Path.GetFileNameWithoutExtension(FileNameOf(e.Name));
						return stem.EndsWith(fragment, StringComparison.OrdinalIgnoreCase) || stem.Contains(fragment, StringComparison.OrdinalIgnoreCase);
					}).ToList();
					if (suffixMatches.Count == 1)
						found = suffixMatches[0];
				}
			}
			if (found != null && used.Add(found.Name))
				ordered.Add(found.Name);
		}
		foreach (Entry entry in modEntries)
		{
			if (used.Add(entry.Name))
				ordered.Add(entry.Name);
		}
		return ordered;
	}

	private static bool ParseBool(JToken token, bool defaultValue)
	{
		if (token.Type == JTokenType.Boolean)
			return token.Value<bool>();
		if (token.Type == JTokenType.Integer)
			return token.Value<long>() != 0;
		if (token.Type == JTokenType.String)
		{
			string value = ((string?)token ?? "").Trim();
			if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1") return true;
			if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0") return false;
		}
		return defaultValue;
	}

	private static int ParsePriority(JToken token, int entryIndex, string fieldName)
	{
		if (token.Type != JTokenType.Integer && token.Type != JTokenType.String)
			throw new InvalidDataException($"List.json entry #{entryIndex} has an invalid {fieldName}; use a positive integer where 1 is the highest priority.");
		if (!int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
			throw new InvalidDataException($"List.json entry #{entryIndex} has an invalid {fieldName}; use a positive integer where 1 is the highest priority.");
		if (value < 1 || value > 1000000)
			throw new InvalidDataException($"List.json entry #{entryIndex} has an out-of-range {fieldName}; use a positive integer from 1 to 1000000 (1 is the highest priority).");
		return value;
	}

	private static JToken? GetPropertyIgnoreCase(JObject obj, string name)
	{
		return obj.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
	}

	private static string DecodeName(byte[] bytes, ushort flags)
	{
		if ((flags & 0x0800) != 0)
			return new UTF8Encoding(false, true).GetString(bytes);
		try
		{
			return new UTF8Encoding(false, true).GetString(bytes);
		}
		catch (DecoderFallbackException)
		{
			return DecodeCodePage(bytes, 936);
		}
	}

	private static string DecodeText(byte[] bytes)
	{
		int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
		try
		{
			return new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
		}
		catch (DecoderFallbackException)
		{
			return DecodeCodePage(bytes, 936).TrimStart('\uFEFF');
		}
	}

	private static string DecodeCodePage(byte[] bytes, uint codePage)
	{
		if (bytes.Length == 0) return "";
		int chars = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, null, 0);
		if (chars <= 0) throw new InvalidDataException("Could not decode text in the modpack archive.");
		char[] buffer = new char[chars];
		int result = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, buffer, chars);
		if (result <= 0) throw new InvalidDataException("Could not decode text in the modpack archive.");
		return new string(buffer, 0, result);
	}
}
