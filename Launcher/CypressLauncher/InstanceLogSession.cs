#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CypressLauncher;

/// <summary>
/// One launched game process's own log file (server_yyyyMMdd_N.log or Client_yyyyMMdd_N.log).
/// Launcher-level lifecycle lines use source=logs. Process stdout is parsed: structured
/// Cypress "log" events (the normal Logs panel) use source=logs, while dedicated server
/// console events ("srv"), status lines and plain game console output use source=console.
/// </summary>
public sealed class InstanceLogSession : IDisposable
{
	private static readonly Regex s_ansiRegex = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
	private static readonly Regex s_consoleLevelRegex = new(@"\[(TRACE|DEBUG|INFO|WARN(?:ING)?|ERR(?:OR)?|FATAL)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
	private static readonly Regex s_whitespaceRegex = new(@"\s+", RegexOptions.Compiled);
	private const int StatusSnapshotIntervalSeconds = 60;
	private readonly bool s_isServer;
	private readonly string s_game;
	private readonly int s_pid;
	private bool s_disposed;
	private string s_lastStatusSignature = "";
	private DateTime s_lastStatusWriteAt = DateTime.MinValue;
	private int s_suppressedStatusLines;

	public string FilePath { get; }
	public bool IsServer => s_isServer;
	public string Game => s_game;
	public int Pid => s_pid;

	internal InstanceLogSession(string filePath, bool isServer, string game, int pid, DateTime startTime)
	{
		FilePath = filePath;
		s_isServer = isServer;
		s_game = game;
		s_pid = pid;

		string kind = isServer ? "server" : "client";
		Write("INFO", "logs", "========== Cypress " + kind + " log session ==========");
		Write("INFO", "logs", $"Session start: {startTime:yyyy-MM-dd HH:mm:ss.fff}");
		Write("INFO", "logs", $"Log file: {filePath}");
		Write("INFO", "logs", $"Game: {game} | PID: {pid} | Launcher PID: {Environment.ProcessId}");
	}

	public void Write(string level, string? source, string message, DateTime? timestamp = null)
	{
		WriteNormalized(LauncherLog.NormalizeLevel(level), source, message, timestamp);
	}

	internal void WriteNormalized(string normalizedLevel, string? source, string message, DateTime? timestamp = null)
	{
		try
		{
			if (s_disposed) return;
			DateTime ts = timestamp ?? DateTime.Now;
			string[] lines = (message ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
				.Select(line => LauncherLog.FormatLine(ts, normalizedLevel, source, line)).ToArray();
			LauncherLog.AppendLogLines(FilePath, lines);
		}
		catch { }
	}

	/// <summary>
	/// Writes one line received on the child process's stdout or stderr.
	/// </summary>
	public void WriteProcessLine(string? line, bool fromStderr = false)
	{
		if (string.IsNullOrEmpty(line)) return;
		string raw = line.TrimEnd('\r');
		if (raw.Length == 0) return;
		raw = s_ansiRegex.Replace(raw, "");

		if (!fromStderr && raw.StartsWith('{') && TryWriteStructuredJson(raw))
			return;

		if (fromStderr)
		{
			Write("ERR", "console", raw);
			return;
		}

		Write(InferConsoleLevel(raw), "console", raw);
	}

	/// <summary>
	/// Converts embedded Cypress JSON console output into the unified text line
	/// format while keeping the event timestamp and severity.
	/// Returns true when the line was handled.
	/// </summary>
	private bool TryWriteStructuredJson(string raw)
	{
		try
		{
			JObject obj = JObject.Parse(raw);
			string type = (string?)obj["t"] ?? "";
			DateTime? timestamp = TryReadTimestamp(obj["ts"]);
			string level = LauncherLog.NormalizeLevel((string?)obj["lvl"]);

			if (type == "log" || type == "srv")
			{
				// The in-app Logs panel shows "log" events; the server's Console panel
				// shows "srv" events. Preserve that distinction as source=logs/console.
				string source = type == "log" ? "logs" : "console";
				Write(level, source, (string?)obj["msg"] ?? "", timestamp);
				return true;
			}

			if (type == "status")
			{
				// The game emits a status JSON every second (FPS, uptime, memory, ...).
				// Writing all of them made the file huge and the viewer slow/memory-heavy.
				// Keep a compact snapshot only when meaningful state changes, or at most
				// once per minute when nothing changes.
				HandleStatus(obj, level, timestamp, raw);
				return true;
			}

			// Other JSON events (player join/leave etc.) are console output as well.
			Write(level, "console", raw, timestamp);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private void HandleStatus(JObject obj, string level, DateTime? timestamp, string raw)
	{
		string col1 = (string?)obj["col1"] ?? "";
		string col2 = (string?)obj["col2"] ?? "";

		var fields = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string part in (col1 + "\t" + col2).Split('\t', StringSplitOptions.RemoveEmptyEntries))
		{
			string field = part.Trim();
			int colon = field.IndexOf(':');
			if (colon <= 0) continue;
			string name = field.Substring(0, colon).Trim();
			string value = field.Substring(colon + 1).Trim();
			if (name.Length > 0) fields[name] = value;
		}

		string signature = string.Join("|", new[]
		{
			Field(fields, "Level"),
			Field(fields, "GameMode"),
			Field(fields, "HostedMode"),
			Field(fields, "TOD"),
			Field(fields, "Platform"),
			Field(fields, "PlayerCount")
		});

		DateTime now = timestamp ?? DateTime.Now;
		bool changed = !string.Equals(signature, s_lastStatusSignature, StringComparison.Ordinal);
		bool intervalDue = s_lastStatusWriteAt == DateTime.MinValue
			|| (now - s_lastStatusWriteAt).TotalSeconds >= StatusSnapshotIntervalSeconds;
		if (!changed && !intervalDue)
		{
			s_suppressedStatusLines++;
			return;
		}

		string compact = s_whitespaceRegex.Replace((col1 + " | " + col2).Trim(), " ").Trim();
		if (compact.Length == 0) compact = raw;
		string prefix = "status: ";
		string suffix = "";
		if (s_lastStatusWriteAt == DateTime.MinValue)
			suffix = " (then only on change or every " + StatusSnapshotIntervalSeconds + "s)";
		else if (s_suppressedStatusLines > 0)
			suffix = " (suppressed " + s_suppressedStatusLines + " unchanged status lines)";
		Write(level, "console", prefix + compact + suffix, timestamp);
		s_lastStatusSignature = signature;
		s_lastStatusWriteAt = now;
		s_suppressedStatusLines = 0;
	}

	private static string Field(System.Collections.Generic.Dictionary<string, string> fields, string name)
	{
		return fields.TryGetValue(name, out string? value) ? value : "";
	}

	private static DateTime? TryReadTimestamp(JToken? token)
	{
		try
		{
			if (token == null || token.Type == JTokenType.Null) return null;
			long ms = token.Value<long>();
			if (ms <= 0) return null;
			return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
		}
		catch { return null; }
	}

	private static string InferConsoleLevel(string line)
	{
		Match m = s_consoleLevelRegex.Match(line);
		if (m.Success)
		{
			string token = m.Groups[1].Value.ToUpperInvariant();
			if (token.StartsWith("WARN")) return "WARN";
			if (token.StartsWith("ERR") || token == "FATAL") return "ERR";
			return "INFO";
		}
		return "INFO";
	}

	public void Dispose()
	{
		if (s_disposed) return;
		try
		{
			Write("INFO", "logs", "========== Cypress " + (s_isServer ? "server" : "client") + " log session closed ==========");
		}
		catch { }
		s_disposed = true;
		LauncherLog.NotifyInstanceLogClosed(FilePath);
	}
}
