#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CypressLauncher;

/// <summary>
/// Launcher diagnostics logger.
/// All logs live in &lt;launcher directory&gt;\logs. Each launcher session gets a
/// Launcher_yyyyMMdd_N.log file; server/client instance logs use the same date and
/// sequence scheme. When more than 15 active .log files exist, the oldest ones are
/// moved into the pending folder; every group of 15 pending logs is compressed
/// into one Logs_yyyyMMdd_N.gz archive.
/// Never throws into the caller.
/// </summary>
internal static class LauncherLog
{
	private const int MaxActiveLogFiles = 15;
	private const int LogCompressionBatchSize = 15;
	private const string PendingLogDirectoryName = "pending";
	private const int MaxLogSequence = 99999;
	private static readonly UTF8Encoding s_utf8NoBom = new(false);
	private static readonly object s_writeLock = new();
	private static readonly object s_fileLock = new();
	private static readonly object s_rotationLock = new();
	private static readonly HashSet<string> s_activeLogPaths = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Regex s_activeLogRegex = new(@"^(server|Client|Launcher)_(\d{8})_(\d+)\.log$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
	private static readonly Regex s_archiveRegex = new(@"^Logs_(\d{8})_(\d+)\.gz$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private static string s_logDirectory = "";
	private static string s_path = "";
	private static bool s_consoleCaptured;

	public static string LogDirectory => s_logDirectory;
	public static string LogPath => s_path;

	public static void Initialize(string[] args)
	{
		try
		{
			s_logDirectory = ResolveLogDirectory();
			Directory.CreateDirectory(s_logDirectory);
			s_path = OpenLauncherLogFile();
			if (string.IsNullOrEmpty(s_path)) return;
			EnforceRetention();

			Write("INFO", "========== Cypress Launcher diagnostics session ==========");
			Write("INFO", $"Session start: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}");
			Write("INFO", $"Log file: {s_path}");
			Write("INFO", $"Version: {GetVersionText()}");
			Write("INFO", $"Process: PID {Environment.ProcessId} | {Environment.ProcessPath ?? "(null)"}");
			Write("INFO", $"CommandLine: {Environment.CommandLine}");
			Write("INFO", $"Args: {args.Length}" + (args.Length > 0 ? " [" + string.Join(" | ", args) + "]" : ""));
			Write("INFO", $"AppContext.BaseDirectory: {AppContext.BaseDirectory}");
			Write("INFO", $"Initial CurrentDirectory: {Environment.CurrentDirectory}");
			Write("INFO", $"OS: {RuntimeInformation.OSDescription} | OSArchitecture={RuntimeInformation.OSArchitecture} | ProcessArchitecture={RuntimeInformation.ProcessArchitecture}");
			Write("INFO", $"Runtime: {RuntimeInformation.FrameworkDescription} | CLR {Environment.Version} | 64bit={Environment.Is64BitProcess}");
			Write("INFO", $"User: {Environment.UserDomainName}\\{Environment.UserName}");
			Write("INFO", $"Temp: {Path.GetTempPath()}");
			Write("INFO", $"AppData: {Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)}");
			Write("INFO", $"LocalAppData: {Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}");
			Write("INFO", $"ProgramData: {Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)}");
			WriteEnvironmentSummary();

			InstallExceptionHandlers();
			if (args.Length == 0) CaptureConsoleError();
		}
		catch { }
	}

	public static void Info(string message) => Write("INFO", message);
	public static void Warn(string message) => Write("WARN", message);
	public static void Error(string message) => Write("ERR", message);

	public static void Exception(string context, Exception? ex)
	{
		if (ex == null)
			Write("ERR", context + ": exception was null");
		else
			Write("ERR", context + ": " + ex);
	}

	public static void Write(string level, string message)
	{
		WriteInternal(NormalizeLevel(level), "launcher", message, null);
	}

	internal static string NormalizeLevel(string? level)
	{
		string value = (level ?? "").Trim().ToUpperInvariant();
		return value switch
		{
			"ERR" or "ERROR" or "FATAL" or "CRITICAL" => "ERR",
			"WARN" or "WARNING" => "WARN",
			"INFO" or "INFORMATION" or "DEBUG" or "TRACE" or "VERBOSE" => "INFO",
			_ => "INFO"
		};
	}

	internal static string FormatLine(DateTime timestamp, string level, string? source, string message)
	{
		string normalizedLevel = NormalizeLevel(level);
		string prefix = $"[{timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{normalizedLevel}]";
		if (!string.IsNullOrEmpty(source)) prefix += $" [source={source}]";
		return prefix + " " + message;
	}

	private static void WriteInternal(string normalizedLevel, string? source, string message, DateTime? timestamp)
	{
		if (string.IsNullOrEmpty(s_path)) return;
		try
		{
			DateTime ts = timestamp ?? DateTime.Now;
			string[] messageLines = (message ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			string[] lines = messageLines.Select(line => FormatLine(ts, normalizedLevel, source, line)).ToArray();
			AppendLogLines(s_path, lines);
		}
		catch { }
	}

	/// <summary>
	/// Appends complete lines with a short-lived append handle. Keeping no persistent
	/// write handle means any external viewer can open/read a live .log with normal
	/// File.ReadAllText/Notepad semantics.
	/// </summary>
	internal static void AppendLogLines(string path, string[] lines)
	{
		if (string.IsNullOrEmpty(path) || lines.Length == 0) return;
		lock (s_writeLock)
		{
			using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
				FileShare.ReadWrite | FileShare.Delete);
			using var writer = new StreamWriter(stream, s_utf8NoBom);
			foreach (string line in lines) writer.WriteLine(line);
		}
	}

	/// <summary>
	/// Allocates the next Launcher log file and installs it as the active launcher writer.
	/// </summary>
	private static string OpenLauncherLogFile()
	{
		lock (s_fileLock)
		{
			string path = AllocateLogPathLocked("Launcher");
			using (new FileStream(path, FileMode.CreateNew, FileAccess.Write,
				FileShare.ReadWrite | FileShare.Delete)) { }
			s_activeLogPaths.Add(path);
			return path;
		}
	}

	/// <summary>
	/// Creates a new per-instance log file (server_/Client_) and its session object.
	/// Returns null when the logs directory/file cannot be created.
	/// </summary>
	public static InstanceLogSession? CreateInstanceLog(bool isServer, string game, int pid, DateTime startTime)
	{
		try
		{
			string prefix = isServer ? "server" : "Client";
			string path;
			lock (s_fileLock)
			{
				path = AllocateLogPathLocked(prefix);
				using (new FileStream(path, FileMode.CreateNew, FileAccess.Write,
					FileShare.ReadWrite | FileShare.Delete)) { }
				s_activeLogPaths.Add(path);
			}

			var session = new InstanceLogSession(path, isServer, game, pid, startTime);
			// Creating a log file may push the active count above the limit. Compression
			// happens outside s_fileLock; the newly opened path is in s_activeLogPaths and
			// will therefore never be compressed while it is still in use.
			EnforceRetention();
			return session;
		}
		catch (Exception ex)
		{
			try { Write("ERR", "Failed to create instance log: " + ex.Message); } catch { }
			return null;
		}
	}

	internal static void NotifyInstanceLogClosed(string path)
	{
		lock (s_fileLock)
		{
			s_activeLogPaths.Remove(path);
		}
		try { EnforceRetention(); } catch { }
	}

	private static string AllocateLogPathLocked(string prefix)
	{
		Directory.CreateDirectory(s_logDirectory);
		string date = DateTime.Now.ToString("yyyyMMdd");
		int start = 1;

		// Scan existing active log names and archived manifests so a number is never
		// reused for the same prefix and date, even after older files were compressed.
		foreach (string file in Directory.GetFiles(s_logDirectory, "*.log"))
		{
			Match m = s_activeLogRegex.Match(Path.GetFileName(file));
			if (!m.Success || m.Groups[1].Value != prefix || m.Groups[2].Value != date) continue;
			if (int.TryParse(m.Groups[3].Value, out int number) && number >= start)
				start = number + 1;
		}
		foreach (string archivedName in GetArchivedOriginalNames())
		{
			Match m = s_activeLogRegex.Match(archivedName);
			if (!m.Success || m.Groups[1].Value != prefix || m.Groups[2].Value != date) continue;
			if (int.TryParse(m.Groups[3].Value, out int number) && number >= start)
				start = number + 1;
		}

		for (int number = start; number <= MaxLogSequence; number++)
		{
			string candidate = Path.Combine(s_logDirectory, $"{prefix}_{date}_{number}.log");
			if (File.Exists(candidate) || s_activeLogPaths.Contains(candidate)) continue;
			return candidate;
		}
		throw new IOException("No free log sequence number for " + prefix + "_" + date);
	}

	/// <summary>
	/// Reads only the archive manifest at the top of each .gz file. Old archives are
	/// plain gzip bundles whose beginning contains one "# Original: filename" line
	/// per archived log.
	/// </summary>
	private static IEnumerable<string> GetArchivedOriginalNames()
	{
		List<string> result = new();
		string[] archives;
		try { archives = Directory.GetFiles(s_logDirectory, "Logs_*.gz"); }
		catch { return result; }
		foreach (string archive in archives)
		{
			try
			{
				using var fs = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				using var gz = new GZipStream(fs, CompressionMode.Decompress);
				using var reader = new StreamReader(gz, s_utf8NoBom, detectEncodingFromByteOrderMarks: true);
				string? line;
				int guard = 0;
				while ((line = reader.ReadLine()) != null && guard++ < 2048)
				{
					if (line.StartsWith("# Original: ", StringComparison.Ordinal))
						result.Add(line.Substring("# Original: ".Length).Trim());
					else if (line.StartsWith("===== BEGIN ", StringComparison.Ordinal))
						break;
					else if (line.Length > 0 && !line.StartsWith("# ", StringComparison.Ordinal))
						break;
				}
			}
			catch { }
		}
		try
		{
			if (!string.IsNullOrEmpty(s_logDirectory) && Directory.Exists(PendingLogDirectory))
			{
				foreach (string pendingFile in Directory.GetFiles(PendingLogDirectory, "*.log"))
				{
					string pendingName = Path.GetFileName(pendingFile);
					if (IsManagedLogName(pendingName)) result.Add(pendingName);
				}
			}
		}
		catch { }
		return result;
	}

	internal static bool IsManagedLogName(string fileName) => s_activeLogRegex.IsMatch(fileName);

	/// <summary>
	/// Keep at most 15 active .log files. When the limit is exceeded, the oldest
	/// closed excess files are moved into the pending folder. Pending logs are
	/// compressed in complete batches of 15: one batch becomes one
	/// Logs_yyyyMMdd_N.gz archive. Open files are never touched.
	/// </summary>
	private static void EnforceRetention()
	{
		try
		{
			lock (s_rotationLock)
			{
				if (string.IsNullOrEmpty(s_logDirectory) || !Directory.Exists(s_logDirectory)) return;
				var managed = new DirectoryInfo(s_logDirectory)
					.GetFiles("*.log")
					.Where(f => IsManagedLogName(f.Name))
					.OrderBy(f => f.LastWriteTimeUtc)
					.ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
				int excess = managed.Count - MaxActiveLogFiles;
				if (excess > 0)
				{
					HashSet<string> active;
					lock (s_fileLock) active = new HashSet<string>(s_activeLogPaths, StringComparer.OrdinalIgnoreCase);

					var candidates = managed
						.Where(f => !active.Contains(f.FullName))
						.Take(excess)
						.ToList();
					if (candidates.Count > 0)
						MoveLogsToPending(candidates);
				}

				// Compress only complete groups so one compression round (15
				// archived logs) produces one gz instead of one gz per evicted log.
				CompressPendingBatches();
			}
		}
		catch (Exception ex)
		{
			try { Write("ERR", "Log retention/compression failed: " + ex.Message); } catch { }
		}
	}

	private static void MoveLogsToPending(List<FileInfo> files)
	{
		Directory.CreateDirectory(PendingLogDirectory);
		foreach (FileInfo file in files)
		{
			string destination = Path.Combine(PendingLogDirectory, file.Name);
			if (File.Exists(destination))
				throw new IOException("Pending log already exists: " + destination);
			File.Move(file.FullName, destination);
		}
	}

	private static void CompressPendingBatches()
	{
		if (string.IsNullOrEmpty(s_logDirectory) || !Directory.Exists(PendingLogDirectory)) return;
		while (true)
		{
			var pending = new DirectoryInfo(PendingLogDirectory)
				.GetFiles("*.log")
				.Where(f => IsManagedLogName(f.Name))
				.OrderBy(f => f.LastWriteTimeUtc)
				.ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (pending.Count < LogCompressionBatchSize) return;
			CompressLogFiles(pending.Take(LogCompressionBatchSize).ToList(), DateTime.Now);
		}
	}

	private static void CompressLogFiles(List<FileInfo> files, DateTime now)
	{
		string stamp = now.ToString("yyyyMMdd");
		int number = 1;
		string archivePath;
		while (true)
		{
			archivePath = Path.Combine(s_logDirectory, $"Logs_{stamp}_{number}.gz");
			if (!File.Exists(archivePath)) break;
			number++;
			if (number > MaxLogSequence) throw new IOException("No free archive sequence number");
		}

		string tempPath = archivePath + ".tmp";
		try
		{
			using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			using (var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: false))
			using (var writer = new StreamWriter(gz, s_utf8NoBom))
			{
				writer.WriteLine("# Cypress log archive");
				writer.WriteLine($"# Created: {now:yyyy-MM-dd HH:mm:ss.fff}");
				writer.WriteLine($"# Files: {files.Count}");
				foreach (FileInfo file in files)
					writer.WriteLine("# Original: " + file.Name);
				foreach (FileInfo file in files)
				{
					string content;
					try { content = File.ReadAllText(file.FullName, Encoding.UTF8); }
					catch (Exception ex)
					{
						content = "[log archive] Could not read file: " + ex.Message;
					}
					writer.WriteLine();
					writer.WriteLine("===== BEGIN " + file.Name + " =====");
					writer.Write(content);
					if (content.Length > 0 && !content.EndsWith("\n", StringComparison.Ordinal))
						writer.WriteLine();
					writer.WriteLine("===== END " + file.Name + " =====");
				}
			}

			File.Move(tempPath, archivePath);
			foreach (FileInfo file in files)
			{
				try { File.Delete(file.FullName); } catch { }
			}
		}
		catch
		{
			try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
			throw;
		}
	}

	private static string ResolveLogDirectory()
	{
		string? envDir = Environment.GetEnvironmentVariable("CYPRESS_LOG_DIR");
		if (!string.IsNullOrWhiteSpace(envDir)) return envDir;
		return Path.Combine(AppContext.BaseDirectory, "logs");
	}

	private static string PendingLogDirectory => Path.Combine(s_logDirectory, PendingLogDirectoryName);

	private static string GetVersionText()
	{
		try
		{
			var assembly = Assembly.GetExecutingAssembly();
			string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
			string? version = assembly.GetName().Version?.ToString();
			return string.IsNullOrWhiteSpace(info) ? (version ?? "unknown") : info;
		}
		catch { return "unknown"; }
	}

	private static void WriteEnvironmentSummary()
	{
		try
		{
			string[] interesting =
			{
				"WEBVIEW2_BROWSER_EXECUTABLE_FOLDER",
				"WEBVIEW2_USER_DATA_FOLDER",
				"CYPRESS_LAUNCHER_LOG",
				"CYPRESS_LOG_DIR",
				"CYPRESS_HYBRID_PRESENCE",
				"CYPRESS_BLAZE_TEST",
				"CYPRESS_BLAZE_DIRECT",
				"CYPRESS_PROXY_ADDRESS",
				"PROCESSOR_ARCHITECTURE"
			};
			foreach (string name in interesting)
			{
				string? value = Environment.GetEnvironmentVariable(name);
				if (!string.IsNullOrEmpty(value))
					Write("INFO", $"Env {name} = {value}");
			}
		}
		catch { }
	}

	private static void InstallExceptionHandlers()
	{
		try
		{
			AppDomain.CurrentDomain.UnhandledException += (_, e) =>
			{
				try
				{
					Exception? ex = e.ExceptionObject as Exception;
					Exception("UnhandledException (terminating=" + e.IsTerminating + ")", ex
						?? new Exception("non-Exception object: " + (e.ExceptionObject?.ToString() ?? "(null)")));
				}
				catch { }
			};
			TaskScheduler.UnobservedTaskException += (_, e) =>
			{
				try { Exception("UnobservedTaskException", e.Exception); } catch { }
			};
			AppDomain.CurrentDomain.ProcessExit += (_, _) =>
			{
				try { Write("INFO", $"ProcessExit: exit code {Environment.ExitCode}"); } catch { }
			};
#if WINDOWS
			try
			{
				System.Windows.Forms.Application.ThreadException += (_, e) =>
				{
					try { Exception("WinForms ThreadException", e.Exception); } catch { }
				};
			}
			catch { }
#endif
		}
		catch { }
	}

	private static void CaptureConsoleError()
	{
		if (s_consoleCaptured) return;
		try
		{
			Console.SetError(new LogForwardingWriter());
			s_consoleCaptured = true;
		}
		catch { }
	}

	private sealed class LogForwardingWriter : TextWriter
	{
		private readonly StringBuilder _pending = new();

		public override Encoding Encoding => Encoding.UTF8;

		public override void Write(char value)
		{
			lock (_pending)
			{
				if (value == '\n') FlushPendingLocked();
				else if (value != '\r') _pending.Append(value);
			}
		}

		public override void Write(string? value)
		{
			if (value == null) return;
			foreach (char c in value) Write(c);
		}

		public override void WriteLine(string? value)
		{
			Write(value);
			Write('\n');
		}

		private void FlushPendingLocked()
		{
			if (_pending.Length == 0) return;
			string line = _pending.ToString();
			_pending.Clear();
			LauncherLog.Info("[stderr] " + line);
		}
	}
}
