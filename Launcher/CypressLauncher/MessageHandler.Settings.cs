#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace CypressLauncher;

public partial class MessageHandler
{
	private static readonly string s_launcherSettingsKey = "LauncherSettings";

	private static JObject CreateDefaultLauncherSettings()
	{
		return new JObject
		{
			["color"] = "yellow",
			["showJoin"] = true,
			["showBrowser"] = true,
			["showHost"] = true,
			["showPlaylists"] = true,
			["showDocs"] = true,
			["showInstances"] = true,
			["showQuickGame"] = true,
			["showQuickGameDir"] = true,
			["showQuickMods"] = true,
			["showSavedServers"] = true,
			["showSideTunnel"] = true,
			["showOfflineServers"] = false,
			["showRecommendedModpackPrompts"] = true,
			["modLoaderMaxCasFileSize"] = "1GB",
			["modLoaderMaxThreads"] = -1,
			["modLoaderLowerThreadPriority"] = true,
			["joinConnectionDisplay"] = "direct",
			["updateUpstream"] = true,
			["updateExpCypress"] = false
		};
	}

	private static JObject MergeLauncherSettings(JObject? saved)
	{
		JObject merged = CreateDefaultLauncherSettings();
		if (saved == null) return merged;

		foreach (var prop in saved.Properties())
		{
			if (prop.Name == "color")
			{
				merged["color"] = NormalizeLauncherColor((string?)prop.Value);
				continue;
			}
			if (prop.Name == "joinConnectionDisplay")
			{
				merged["joinConnectionDisplay"] = NormalizeJoinConnectionDisplay((string?)prop.Value);
				continue;
			}
			if (prop.Name == "modLoaderMaxCasFileSize")
			{
				merged["modLoaderMaxCasFileSize"] = NormalizeModLoaderMaxCasFileSize((string?)prop.Value);
				continue;
			}
			if (prop.Name == "modLoaderMaxThreads")
			{
				merged["modLoaderMaxThreads"] = NormalizeModLoaderMaxThreads(prop.Value);
				continue;
			}
			if (merged[prop.Name]?.Type == JTokenType.Boolean && prop.Value.Type == JTokenType.Boolean)
				merged[prop.Name] = (bool)prop.Value;
		}

		return merged;
	}

	private static string NormalizeLauncherColor(string? value)
	{
		string color = (value ?? "").Trim().ToLowerInvariant();
		return color is "white" or "black" or "yellow" ? color : "yellow";
	}

	private static string NormalizeJoinConnectionDisplay(string? value)
	{
		string display = (value ?? "").Trim().ToLowerInvariant();
		return display is "relay" or "both" ? display : "direct";
	}

	private static string NormalizeModLoaderMaxCasFileSize(string? value)
	{
		string size = (value ?? "").Trim().ToUpperInvariant();
		return size is "1GB" or "512MB" or "256MB" ? size : "1GB";
	}

	private static int NormalizeModLoaderMaxThreads(JToken? value)
	{
		if (value == null || value.Type == JTokenType.Null)
			return -1;

		int threads;
		if (value.Type == JTokenType.Integer)
			threads = value.Value<int>();
		else if (!int.TryParse(value.ToString(), out threads))
			return -1;

		if (threads == 0)
			return 1;
		if (threads < -1)
			return -1;
		if (threads > 128)
			return 128;
		return threads;
	}

	private JObject LoadSavedLauncherSettings()
	{
		try
		{
			string filePath = Path.Combine(GetAppdataDir(), s_launcherSavedataFilename);
			if (File.Exists(filePath))
			{
				JObject root = JObject.Parse(File.ReadAllText(filePath));
				return MergeLauncherSettings(root[s_launcherSettingsKey] as JObject);
			}
		}
		catch { }
		return CreateDefaultLauncherSettings();
	}

	private static string GetLauncherColorFromRoot(JObject root)
	{
		if (root[s_launcherSettingsKey] is JObject saved && saved["color"] != null)
			return NormalizeLauncherColor((string?)saved["color"]);
		return (bool?)root["DarkMode"] == true ? "black" : "yellow";
	}

	private static void SetLauncherColorInRoot(JObject root, string? value)
	{
		string color = NormalizeLauncherColor(value);
		JObject settings = root[s_launcherSettingsKey] as JObject ?? new JObject();
		settings["color"] = color;
		root[s_launcherSettingsKey] = settings;
		root["DarkMode"] = color == "black";
	}

	private void OnSaveLauncherSettings(JObject msg)
	{
		try
		{
			string filePath = Path.Combine(GetAppdataDir(), s_launcherSavedataFilename);
			JObject root = File.Exists(filePath) ? JObject.Parse(File.ReadAllText(filePath)) : new JObject();
			JObject incoming = msg["settings"] as JObject ?? new JObject();
			JObject settings = MergeLauncherSettings(root[s_launcherSettingsKey] as JObject);

			foreach (var prop in incoming.Properties())
			{
				if (prop.Name == "color")
				{
					settings["color"] = NormalizeLauncherColor((string?)prop.Value);
					continue;
				}
				if (prop.Name == "joinConnectionDisplay")
				{
					settings["joinConnectionDisplay"] = NormalizeJoinConnectionDisplay((string?)prop.Value);
					continue;
				}
				if (prop.Name == "modLoaderMaxCasFileSize")
				{
					settings["modLoaderMaxCasFileSize"] = NormalizeModLoaderMaxCasFileSize((string?)prop.Value);
					continue;
				}
				if (prop.Name == "modLoaderMaxThreads")
				{
					settings["modLoaderMaxThreads"] = NormalizeModLoaderMaxThreads(prop.Value);
					continue;
				}
				if (settings[prop.Name]?.Type == JTokenType.Boolean && prop.Value.Type == JTokenType.Boolean)
					settings[prop.Name] = (bool)prop.Value;
			}

			root[s_launcherSettingsKey] = settings;
			root["DarkMode"] = (string?)settings["color"] == "black";
			File.WriteAllText(filePath, root.ToString());
		}
		catch (Exception ex)
		{
			LauncherLog.Exception("Failed to save launcher settings", ex);
		}
	}

	private void OnOpenLauncherDataDir()
	{
		string dir = GetAppdataDir();
		try
		{
			Process.Start(new ProcessStartInfo
			{
				FileName = dir,
				UseShellExecute = true
			});
		}
		catch (Exception ex)
		{
			try
			{
				Process.Start(new ProcessStartInfo
				{
					FileName = "explorer.exe",
					Arguments = "\"" + dir + "\"",
					UseShellExecute = false
				});
			}
			catch
			{
				SendStatus("Failed to open launcher data folder: " + ex.Message, "error");
			}
		}
	}

	private void OnResetLauncherData()
	{
		string appDataDir = GetAppdataDir();
		string? webView2Dir = Program.WebView2DataDirectory;
		string exePath = Path.Combine(AppContext.BaseDirectory, "CypressLauncher.exe");
		string tempDir = Path.Combine(Path.GetTempPath(), "cypress-reset", Environment.ProcessId.ToString());
		string scriptPath = Path.Combine(tempDir, "reset.ps1");
		string logPath = Path.Combine(tempDir, "reset.log");

		try
		{
			Directory.CreateDirectory(tempDir);
		}
		catch (Exception ex)
		{
			Send(new JObject { ["type"] = "launcherDataReset", ["ok"] = false, ["error"] = ex.Message });
			return;
		}

		string targetList = PsQuote(appDataDir);
		if (!string.IsNullOrWhiteSpace(webView2Dir))
			targetList += ", " + PsQuote(webView2Dir);

		string script = $$"""
$ErrorActionPreference = 'SilentlyContinue'
$log = {{PsQuote(logPath)}}
function Write-ResetLog([string]$message) { Add-Content -LiteralPath $log -Value ((Get-Date -Format o) + ' ' + $message) }
Write-ResetLog 'waiting for launcher to exit'
for ($i = 0; $i -lt 40; $i++) {
    if (-not (Get-Process -Id {{Environment.ProcessId}} -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 150
}
Start-Sleep -Milliseconds 250
$targets = @({{targetList}})
for ($attempt = 0; $attempt -lt 40; $attempt++) {
    $remaining = $false
    foreach ($target in $targets) {
        if ($target -and (Test-Path -LiteralPath $target)) {
            try { [System.IO.Directory]::Delete($target, $true) }
            catch {
                try { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop }
                catch { $remaining = $true }
            }
        }
    }
    if (-not $remaining) { break }
    Start-Sleep -Milliseconds 300
}
foreach ($target in $targets) {
    if ($target -and (Test-Path -LiteralPath $target)) { Write-ResetLog ('leftover: ' + $target) }
}
Write-ResetLog 'starting launcher'
try {
    Start-Process -FilePath {{PsQuote(exePath)}} -WorkingDirectory {{PsQuote(AppContext.BaseDirectory)}}
} catch {
    Write-ResetLog ('restart failed: ' + $_.Exception.Message)
}
""";

		try
		{
			File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
			string powershellPath = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
			if (!File.Exists(powershellPath)) powershellPath = "powershell.exe";
			var startInfo = new ProcessStartInfo
			{
				FileName = powershellPath,
				Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
				WorkingDirectory = tempDir,
				UseShellExecute = true,
				CreateNoWindow = true,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			Process.Start(startInfo);
		}
		catch (Exception ex)
		{
			LauncherLog.Exception("Failed to start launcher data reset", ex);
			Send(new JObject { ["type"] = "launcherDataReset", ["ok"] = false, ["error"] = ex.Message });
			return;
		}

		Send(new JObject { ["type"] = "launcherDataReset", ["ok"] = true });
		try { KillAllInstances(); } catch { }
		LauncherLog.Info("Launcher data reset scheduled; restarting launcher");
		Environment.Exit(0);
	}
}
