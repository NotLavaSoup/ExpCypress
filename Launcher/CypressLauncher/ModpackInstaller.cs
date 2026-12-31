#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CypressLauncher;

internal sealed class ModpackInstallOutcome
{
	public string PackName { get; init; } = "";
	public string SourceUrl { get; init; } = "";
	public string ArchiveSha256 { get; init; } = "";
	public string InstalledAtUtc { get; init; } = "";
	public List<ModpackListedMod> ModsHighToLow { get; init; } = new();
	public int ModCount => ModsHighToLow.Count;
}

internal sealed class ModLoaderSettings
{
	public const string DefaultMaxCasFileSize = "1GB";
	public const int DefaultMaxThreads = -1;
	public const bool DefaultLowerThreadPriority = true;

	public string MaxCasFileSize { get; init; } = DefaultMaxCasFileSize;
	public int MaxThreads { get; init; } = DefaultMaxThreads;
	public bool LowerThreadPriority { get; init; } = DefaultLowerThreadPriority;

	public ModLoaderSettings Normalized()
	{
		string cas = (MaxCasFileSize ?? "").Trim().ToUpperInvariant();
		if (cas != "1GB" && cas != "512MB" && cas != "256MB")
			cas = DefaultMaxCasFileSize;

		int threads = MaxThreads;
		if (threads == 0)
			threads = 1;
		else if (threads < -1)
			threads = DefaultMaxThreads;
		else if (threads > 128)
			threads = 128;

		return new ModLoaderSettings
		{
			MaxCasFileSize = cas,
			MaxThreads = threads,
			LowerThreadPriority = LowerThreadPriority
		};
	}
}

internal static class ModpackInstaller
{
	public const string MetadataFileName = ".cypress-modpack.json";
	public const string TempPackPrefix = "__cypress_";
	private const long MaxDownloadBytes = 2L * 1024 * 1024 * 1024;
	private const int MaxUrlLength = 2048;
	private const int MaxPackNameLength = 48;

	public static string GetModDataRoot(string gameDir) => Path.Combine(gameDir, "ModData");

	public static string[] GetInstalledPacks(string gameDir)
	{
		string root = GetModDataRoot(gameDir);
		if (!Directory.Exists(root))
			return Array.Empty<string>();
		return Directory.GetDirectories(root)
			.Select(Path.GetFileName)
			.Where(name => !string.IsNullOrEmpty(name) && !name!.StartsWith(TempPackPrefix, StringComparison.OrdinalIgnoreCase))
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
			.ToArray()!;
	}

	public static bool TryNormalizeUrl(string? raw, out string url, out string error)
	{
		url = "";
		error = "";
		if (string.IsNullOrWhiteSpace(raw))
		{
			error = "The modpack download link is empty or invalid.";
			return false;
		}
		raw = raw.Trim();
		if (raw.Length > MaxUrlLength)
		{
			error = "The modpack download link is too long.";
			return false;
		}
		if (raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
		{
			error = "The modpack download link contains invalid characters.";
			return false;
		}
		if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
			|| (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
			|| string.IsNullOrWhiteSpace(uri.Host))
		{
			error = "The modpack download link must be an http:// or https:// URL.";
			return false;
		}
		url = raw;
		return true;
	}

	public static bool TryNormalizePackName(string? input, out string name, out string error)
	{
		name = "";
		error = "";
		string trimmed = (input ?? "").Trim();
		if (trimmed.Length == 0)
		{
			error = "Enter a name for the ModData folder.";
			return false;
		}
		if (trimmed.Length > MaxPackNameLength)
		{
			error = $"ModData names cannot be longer than {MaxPackNameLength} characters.";
			return false;
		}
		if (trimmed == "." || trimmed == ".." || trimmed.EndsWith('.') || trimmed.EndsWith(' '))
		{
			error = "That ModData name is not valid.";
			return false;
		}
		if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed.Any(c => c < 32) || trimmed.Contains('/') || trimmed.Contains('\\'))
		{
			error = "ModData names cannot contain \\ / : * ? \" < > |.";
			return false;
		}
		string stem = trimmed.Split('.')[0].Trim().ToUpperInvariant();
		if (stem is "CON" or "PRN" or "AUX" or "NUL"
			|| (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] >= '1' && stem[3] <= '9'))
		{
			error = "That ModData name is reserved by Windows.";
			return false;
		}
		if (trimmed.StartsWith(TempPackPrefix, StringComparison.OrdinalIgnoreCase))
		{
			error = "ModData names starting with __cypress_ are reserved by the launcher.";
			return false;
		}
		name = trimmed;
		return true;
	}

	public static string SuggestPackName(string url, string gameDir)
	{
		string candidate = "";
		if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
		{
			foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
			{
				int equals = part.IndexOf('=');
				if (equals <= 0) continue;
				string key = part[..equals];
				if (!key.Equals("fn", StringComparison.OrdinalIgnoreCase)
					&& !key.Equals("filename", StringComparison.OrdinalIgnoreCase)
					&& !key.Equals("file", StringComparison.OrdinalIgnoreCase)
					&& !key.Equals("name", StringComparison.OrdinalIgnoreCase))
					continue;
				string value = part[(equals + 1)..];
				try { value = Uri.UnescapeDataString(value.Replace('+', ' ')); } catch { }
				string fromQuery = Path.GetFileNameWithoutExtension(value);
				if (TryNormalizePackName(fromQuery, out string queryCandidate, out _) && queryCandidate.Length > 0)
				{
					candidate = queryCandidate;
					break;
				}
			}
		}
		if (candidate.Length == 0 && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri2))
		{
			string last = uri2.Segments.Length > 0 ? uri2.Segments[^1] : "";
			try { last = Uri.UnescapeDataString(last); } catch { }
			candidate = Path.GetFileNameWithoutExtension(last);
		}
		if (!TryNormalizePackName(candidate, out candidate, out _) || candidate.Length == 0)
			candidate = "ServerPack";
		if (candidate.Length > 32)
			candidate = candidate[..32].TrimEnd('.', ' ');

		string root = GetModDataRoot(gameDir);
		HashSet<string> existing = new(
			(Directory.Exists(root) ? Directory.GetDirectories(root).Select(Path.GetFileName) : Enumerable.Empty<string>())
			.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!), StringComparer.OrdinalIgnoreCase);
		if (!existing.Contains(candidate))
			return candidate;
		for (int i = 2; i < 1000; i++)
		{
			string suffix = "_" + i.ToString(CultureInfo.InvariantCulture);
			string stem = candidate.Length + suffix.Length > MaxPackNameLength ? candidate[..(MaxPackNameLength - suffix.Length)].TrimEnd('.', ' ') : candidate;
			string next = stem + suffix;
			if (!existing.Contains(next))
				return next;
		}
		return "ServerPack_" + Guid.NewGuid().ToString("N")[..6];
	}

	public static string ReadSourceUrl(string gameDir, string? packName)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(packName) || !TryNormalizePackName(packName, out string normalized, out _))
				return "";
			string metadataPath = Path.Combine(GetModDataRoot(gameDir), normalized, MetadataFileName);
			if (!File.Exists(metadataPath))
				return "";
			JObject metadata = JObject.Parse(File.ReadAllText(metadataPath));
			string raw = ((string?)metadata["sourceUrl"]) ?? "";
			return TryNormalizeUrl(raw, out string url, out _) ? url : "";
		}
		catch
		{
			return "";
		}
	}

	public static void SafeDeleteDirectory(string path)
	{
		DirectoryInfo di = new(path);
		if (!di.Exists)
			return;
		if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
		{
			di.Delete();
			return;
		}
		foreach (FileSystemInfo entry in di.EnumerateFileSystemInfos())
		{
			if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
			{
				if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
					entry.Attributes &= ~FileAttributes.ReadOnly;
				entry.Delete();
			}
			else if (entry is DirectoryInfo subDir)
			{
				SafeDeleteDirectory(subDir.FullName);
			}
			else
			{
				if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
					entry.Attributes &= ~FileAttributes.ReadOnly;
				entry.Delete();
			}
		}
		di.Delete();
	}

	/// <summary>
	/// Copies the bundled Frosty-based loader runtime to a writable location under
	/// LocalAppData. Its signature covers every runtime file, so a rebuilt loader is
	/// picked up automatically without wiping generated Frosty caches.
	/// </summary>
	public static void PrepareLoaderRuntime(string bundledDir, string localDir)
	{
		if (!Directory.Exists(bundledDir))
			throw new DirectoryNotFoundException("The bundled mod loader was not found: " + bundledDir);
		if (!File.Exists(Path.Combine(bundledDir, "CypressModLoader.exe")))
			throw new FileNotFoundException("CypressModLoader.exe is missing from the bundled mod loader.", Path.Combine(bundledDir, "CypressModLoader.exe"));
		if (!File.Exists(Path.Combine(bundledDir, "Profiles", "PVZ2SDK.dll")))
			throw new FileNotFoundException("PVZ2SDK.dll is missing from the bundled mod loader.");

		List<string> files = Directory.EnumerateFiles(bundledDir, "*", SearchOption.AllDirectories)
			.Select(f => Path.GetRelativePath(bundledDir, f))
			.Where(rel => !rel.Equals("Caches", StringComparison.OrdinalIgnoreCase)
				&& !rel.StartsWith("Caches" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
				&& !rel.Equals(".runtime-signature", StringComparison.OrdinalIgnoreCase))
			.OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
			.ToList();

		using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		byte[] buffer = new byte[131072];
		foreach (string rel in files)
		{
			string path = Path.Combine(bundledDir, rel);
			long length = new FileInfo(path).Length;
			hash.AppendData(Encoding.UTF8.GetBytes(rel.Replace('\\', '/')));
			hash.AppendData(BitConverter.GetBytes(length));
			using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			int read;
			while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
				hash.AppendData(buffer, 0, read);
		}
		string signature = Convert.ToHexString(hash.GetHashAndReset());
		string markerPath = Path.Combine(localDir, ".runtime-signature");
		if (File.Exists(markerPath) && File.Exists(Path.Combine(localDir, "CypressModLoader.exe")))
		{
			try
			{
				if (File.ReadAllText(markerPath).Trim().Equals(signature, StringComparison.OrdinalIgnoreCase))
					return;
			}
			catch { }
		}

		Directory.CreateDirectory(localDir);
		foreach (string rel in files)
		{
			string src = Path.Combine(bundledDir, rel);
			string dst = Path.Combine(localDir, rel);
			string? dstDir = Path.GetDirectoryName(dst);
			if (!string.IsNullOrEmpty(dstDir))
				Directory.CreateDirectory(dstDir);
			File.Copy(src, dst, true);
		}
		File.WriteAllText(markerPath, signature);
	}

	public static async Task<ModpackInstallOutcome> InstallAsync(
		string gameDir,
		string sourceUrl,
		string targetPackName,
		bool overwrite,
		string appDataDir,
		string bundledLoaderDir,
		Action<string, double, bool>? onProgress,
		CancellationToken ct,
		ModLoaderSettings? loaderSettings = null)
	{
		if (!TryNormalizeUrl(sourceUrl, out string normalizedUrl, out string urlError))
			throw new InvalidOperationException(urlError);
		if (!TryNormalizePackName(targetPackName, out string cleanPackName, out string nameError))
			throw new InvalidOperationException(nameError);
		ModLoaderSettings options = (loaderSettings ?? new ModLoaderSettings()).Normalized();

		string modDataRoot = GetModDataRoot(gameDir);
		Directory.CreateDirectory(modDataRoot);
		string targetPath = Path.Combine(modDataRoot, cleanPackName);
		if (overwrite && !Directory.Exists(targetPath))
			throw new InvalidOperationException("The ModData you chose to overwrite no longer exists.");
		if (!overwrite && Directory.Exists(targetPath))
			throw new InvalidOperationException("A ModData with that name already exists. Choose another name or select overwrite.");

		string localRuntimeDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cypress", "ModLoader");
		string workId = Guid.NewGuid().ToString("N");
		string stagingRoot = Path.Combine(appDataDir, "ModPacks", "staging", workId);
		string modsRoot = Path.Combine(stagingRoot, "mods");
		string loaderWorkDir = Path.Combine(stagingRoot, "loader");
		string zipPath = Path.Combine(stagingRoot, "download.zip");
		string tempPackName = TempPackPrefix + "tmp_" + workId[..10];
		string tempModDataPath = Path.Combine(modDataRoot, tempPackName);
		string backupPath = Path.Combine(modDataRoot, TempPackPrefix + "bak_" + workId[..10]);
		bool movedIntoTarget = false;
		bool backupCreated = false;

		try
		{
			Directory.CreateDirectory(stagingRoot);
			Directory.CreateDirectory(modsRoot);
			Directory.CreateDirectory(loaderWorkDir);
			if (Directory.Exists(tempModDataPath))
				SafeDeleteDirectory(tempModDataPath);

			Report(onProgress, "preparing_loader", 1, false);
			PrepareLoaderRuntime(bundledLoaderDir, localRuntimeDir);
			ct.ThrowIfCancellationRequested();

			Report(onProgress, "downloading", 3, false);
			(string archiveSha256, long downloadedBytes) = await DownloadAsync(normalizedUrl, zipPath, onProgress, ct);
			if (downloadedBytes == 0)
				throw new InvalidDataException("The downloaded modpack is empty.");
			ct.ThrowIfCancellationRequested();

			Report(onProgress, "extracting", 50, false);
			ModpackArchiveContents archive = await Task.Run(() =>
				ModpackArchive.Extract(zipPath, modsRoot,
					(stage, percent, indeterminate) => Report(onProgress, "extracting", 50 + Math.Clamp(percent, 0, 100) * 0.06, indeterminate),
					ct), ct);
			ct.ThrowIfCancellationRequested();
			if (archive.ModsHighToLow.Count == 0)
				throw new InvalidDataException("List.json does not enable any mods.");
			if (archive.UsedLegacyListFallback)
				LauncherLog.Warn("[modpack] List.json only contains comments; using the legacy comment ordering.");

			// Frosty applies mods in argument order, so pass lowest priority first and let the
			// highest-priority mod (priority 1) run last and win conflicting resources.
			string[] modPaths = archive.ModsHighToLow.AsEnumerable().Reverse().Select(m => m.RelativePath).ToArray();
			LauncherLog.Info("[modpack] Priority ranking (1 = highest): " + string.Join(", ", archive.ModsHighToLow.Select(m => $"#{m.Priority} {m.FileName}")));
			LauncherLog.Info("[modpack] Frosty apply order (lowest to highest): " + string.Join(" -> ", archive.ModsHighToLow.AsEnumerable().Reverse().Select(m => m.FileName)));
			LauncherLog.Info($"[modpack] Loader options: MaxCasFileSize={options.MaxCasFileSize}, MaxThreads={options.MaxThreads}, LowerThreadPriority={options.LowerThreadPriority}");
			JObject job = new()
			{
				["GameDir"] = gameDir,
				["RuntimeDir"] = localRuntimeDir,
				["ModRoot"] = modsRoot,
				["ModPackName"] = tempPackName,
				["WorkDir"] = loaderWorkDir,
				["LogPath"] = Path.Combine(loaderWorkDir, "loader.log"),
				["Mods"] = new JArray(modPaths),
				["MaxThreads"] = options.MaxThreads,
				["MaxCasFileSize"] = options.MaxCasFileSize,
				["LowerThreadPriority"] = options.LowerThreadPriority
			};
			string jobPath = Path.Combine(stagingRoot, "job.json");
			File.WriteAllText(jobPath, job.ToString(Formatting.Indented), new UTF8Encoding(false));

			Report(onProgress, "installing", 58, false);
			await RunLoaderAsync(jobPath, localRuntimeDir, loaderWorkDir, onProgress, ct);
			ct.ThrowIfCancellationRequested();

			string patchDir = Path.Combine(tempModDataPath, "Update", "Patch", "Data");
			string modsJsonPath = Path.Combine(patchDir, "mods.json");
			if (!Directory.Exists(Path.Combine(tempModDataPath, "Data"))
				|| !File.Exists(Path.Combine(patchDir, "layout.toc"))
				|| !File.Exists(modsJsonPath))
			{
				throw new InvalidOperationException("The mod loader finished without producing a complete ModData.");
			}

			JArray builtMods = JArray.Parse(File.ReadAllText(modsJsonPath));
			if (builtMods.Count != modPaths.Length)
				throw new InvalidOperationException($"The mod loader produced {builtMods.Count} mods, expected {modPaths.Length}.");

			string installedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			JArray metadataMods = new();
			foreach (ModpackListedMod mod in archive.ModsHighToLow)
			{
				string normalizedRelative = mod.RelativePath.Replace('\\', '/');
				JObject? built = builtMods.OfType<JObject>().FirstOrDefault(o =>
					((string?)o["file_name"] ?? "").Replace('\\', '/').Equals(normalizedRelative, StringComparison.OrdinalIgnoreCase));
				metadataMods.Add(new JObject
				{
					["file"] = normalizedRelative,
					["priority"] = mod.Priority,
					["name"] = (string?)built?["name"] ?? mod.FileName,
					["version"] = (string?)built?["version"] ?? "",
					["category"] = (string?)built?["category"] ?? ""
				});
			}
			JObject metadata = new()
			{
				["format"] = 1,
				["sourceUrl"] = normalizedUrl,
				["packName"] = cleanPackName,
				["installedAtUtc"] = installedAt,
				["archiveSha256"] = archiveSha256,
				["mods"] = metadataMods
			};
			File.WriteAllText(Path.Combine(tempModDataPath, MetadataFileName), metadata.ToString(Formatting.Indented), new UTF8Encoding(false));

			Report(onProgress, "finalizing", 97, false);
			if (Directory.Exists(targetPath))
			{
				if (!overwrite)
					throw new InvalidOperationException("A ModData with that name already exists.");
				if (Directory.Exists(backupPath))
					SafeDeleteDirectory(backupPath);
				Directory.Move(targetPath, backupPath);
				backupCreated = true;
			}
			try
			{
				Directory.Move(tempModDataPath, targetPath);
				movedIntoTarget = true;
			}
			catch
			{
				if (backupCreated && !Directory.Exists(targetPath) && Directory.Exists(backupPath))
				{
					try { Directory.Move(backupPath, targetPath); backupCreated = false; } catch { }
				}
				throw;
			}
			if (backupCreated)
			{
				try { SafeDeleteDirectory(backupPath); backupCreated = false; } catch { }
			}

			Report(onProgress, "complete", 100, false);
			return new ModpackInstallOutcome
			{
				PackName = cleanPackName,
				SourceUrl = normalizedUrl,
				ArchiveSha256 = archiveSha256,
				InstalledAtUtc = installedAt,
				ModsHighToLow = archive.ModsHighToLow
			};
		}
		finally
		{
			if (!movedIntoTarget && Directory.Exists(tempModDataPath))
			{
				try { SafeDeleteDirectory(tempModDataPath); } catch { }
			}
			if (backupCreated && Directory.Exists(backupPath))
			{
				if (Directory.Exists(targetPath))
				{
					try { SafeDeleteDirectory(backupPath); } catch { }
				}
				else
				{
					try { Directory.Move(backupPath, targetPath); } catch { }
				}
			}
			try { SafeDeleteDirectory(stagingRoot); } catch { }
		}
	}

	private static void Report(Action<string, double, bool>? onProgress, string stage, double percent, bool indeterminate)
	{
		try { onProgress?.Invoke(stage, percent, indeterminate); } catch { }
	}

	private static async Task<(string Sha256, long Bytes)> DownloadAsync(
		string url, string destination, Action<string, double, bool>? onProgress, CancellationToken ct)
	{
		using HttpClientHandler handler = new()
		{
			AllowAutoRedirect = true,
			MaxAutomaticRedirections = 5,
			AutomaticDecompression = DecompressionMethods.None
		};
		using HttpClient client = new(handler) { Timeout = TimeSpan.FromMinutes(10) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd("CypressLauncher/2.1.3");

		using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
		if (!response.IsSuccessStatusCode)
			throw new InvalidOperationException($"Download failed: HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
		if (response.RequestMessage?.RequestUri != null
			&& (!response.RequestMessage.RequestUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
				&& !response.RequestMessage.RequestUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
		{
			throw new InvalidOperationException("The modpack link redirected to an unsupported protocol.");
		}

		long? contentLength = response.Content.Headers.ContentLength;
		if (contentLength.HasValue && contentLength.Value > MaxDownloadBytes)
			throw new InvalidDataException("The modpack is too large to download (over 2 GB).");

		await using Stream input = await response.Content.ReadAsStreamAsync(ct);
		await using FileStream output = new(destination, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
		using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		byte[] buffer = new byte[131072];
		long received = 0;
		Stopwatch reportWatch = Stopwatch.StartNew();
		double lastPercent = -1;
		if (!contentLength.HasValue)
			Report(onProgress, "downloading", 25, true);
		while (true)
		{
			ct.ThrowIfCancellationRequested();
			int read = await input.ReadAsync(buffer, ct);
			if (read <= 0) break;
			received += read;
			if (received > MaxDownloadBytes)
				throw new InvalidDataException("The modpack is too large to download (over 2 GB).");
			hash.AppendData(buffer, 0, read);
			await output.WriteAsync(buffer.AsMemory(0, read), ct);
			double percent;
			if (contentLength.HasValue && contentLength.Value > 0)
			{
				percent = 3 + (double)received / contentLength.Value * 45;
				if (percent - lastPercent >= 0.5 || received == contentLength.Value)
				{
					lastPercent = percent;
					Report(onProgress, "downloading", percent, false);
				}
			}
			else if (reportWatch.ElapsedMilliseconds >= 200)
			{
				reportWatch.Restart();
				Report(onProgress, "downloading", 25, true);
			}
		}
		await output.FlushAsync(ct);
		if (contentLength.HasValue && received != contentLength.Value)
			throw new IOException($"The download was incomplete ({received} of {contentLength.Value} bytes).");
		string sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
		Report(onProgress, "downloading", 48, false);
		return (sha256, received);
	}

	private static async Task RunLoaderAsync(string jobPath, string runtimeDir, string loaderWorkDir, Action<string, double, bool>? onProgress, CancellationToken ct)
	{
		string helperExe = Path.Combine(runtimeDir, "CypressModLoader.exe");
		ProcessStartInfo psi = new()
		{
			FileName = helperExe,
			Arguments = "\"" + jobPath + "\"",
			WorkingDirectory = runtimeDir,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = new UTF8Encoding(false),
			StandardErrorEncoding = new UTF8Encoding(false)
		};

		using Process process = new() { StartInfo = psi };
		try
		{
			if (!process.Start())
				throw new InvalidOperationException("Could not start the built-in mod loader.");
		}
		catch (Exception ex) when (ex is not InvalidOperationException)
		{
			throw new InvalidOperationException("Could not start the built-in mod loader: " + ex.Message, ex);
		}

		string? helperError = null;
		bool helperDone = false;
		Task stdoutTask = Task.Run(async () =>
		{
			string? line;
			while ((line = await process.StandardOutput.ReadLineAsync()) != null)
			{
				if (string.IsNullOrWhiteSpace(line)) continue;
				try
				{
					JObject evt = JObject.Parse(line);
					string type = ((string?)evt["type"]) ?? "";
					if (type == "progress")
					{
						string stage = ((string?)evt["stage"]) ?? "";
						double percent = (double)(evt["percent"] ?? 0);
						bool indeterminate = (bool)(evt["indeterminate"] ?? false);
						Report(onProgress, MapLoaderStage(stage), 58 + Math.Clamp(percent, 0, 100) * 0.38, indeterminate);
					}
					else if (type == "log")
					{
						string message = ((string?)evt["message"]) ?? "";
						if (!string.IsNullOrEmpty(message))
							LauncherLog.Info("[modloader] " + message);
					}
					else if (type == "error")
					{
						helperError = ((string?)evt["message"]) ?? "Mod loader error.";
						LauncherLog.Error("[modloader] " + helperError);
					}
					else if (type == "done")
					{
						helperDone = (bool)(evt["success"] ?? false);
					}
				}
				catch (Exception ex)
				{
					LauncherLog.Warn("[modloader] Non-JSON output: " + line + " (" + ex.Message + ")");
				}
			}
		});

		Task<string> stderrTask = process.StandardError.ReadToEndAsync();
		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeoutCts.CancelAfter(TimeSpan.FromMinutes(20));
		bool timedOut = false;
		try
		{
			await process.WaitForExitAsync(timeoutCts.Token);
		}
		catch (OperationCanceledException)
		{
			try { process.Kill(entireProcessTree: true); } catch { }
			try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
			timedOut = !ct.IsCancellationRequested;
			if (timedOut)
				throw new TimeoutException("The built-in mod loader timed out after 20 minutes.");
			throw;
		}
		finally
		{
			try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
		}
		string stderr = "";
		try { stderr = await stderrTask; } catch { }
		if (!string.IsNullOrWhiteSpace(stderr))
			LauncherLog.Warn("[modloader stderr] " + stderr.Trim());

		if (process.ExitCode != 0 || !helperDone)
		{
			string tail = ReadLogTail(Path.Combine(loaderWorkDir, "loader.log"));
			string message = !string.IsNullOrWhiteSpace(helperError)
				? helperError!
				: $"The built-in mod loader failed (exit code {process.ExitCode}).";
			if (!string.IsNullOrWhiteSpace(tail))
				message += " " + tail;
			throw new InvalidOperationException(message);
		}
	}

	private static string MapLoaderStage(string stage)
	{
		return stage switch
		{
			"Preparing" => "preparing",
			"Loading game data" => "indexing_game",
			"Loading mods" => "loading_mods",
			"Applying handlers" => "applying_handlers",
			"Preparing ModData" => "preparing_moddata",
			"Creating ModData links" => "creating_links",
			"Applying mods" => "applying_mods",
			"Writing archives" => "writing_archives",
			"Writing manifest" => "finalizing",
			"Finalizing" => "finalizing",
			"Done" => "finalizing",
			_ => "installing"
		};
	}

	private static string ReadLogTail(string logPath)
	{
		try
		{
			if (!File.Exists(logPath)) return "";
			string[] lines = File.ReadAllLines(logPath);
			IEnumerable<string> tail = lines.Reverse().Where(l => !l.Contains("[error]") && !l.Contains("[warn]")).Reverse().TakeLast(2);
			IEnumerable<string> errors = lines.Reverse().Where(l => l.Contains("[error]")).Take(2).Reverse();
			string combined = string.Join(" ", errors.Concat(tail)).Trim();
			if (combined.Length > 600)
				combined = combined[^600..];
			return combined;
		}
		catch
		{
			return "";
		}
	}
}
