#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace CypressLauncher;

public partial class MessageHandler
{
	private sealed class PendingModpackRequest
	{
		public string Id { get; init; } = "";
		public string Url { get; init; } = "";
		public int ClientPid { get; init; }
		public bool Required { get; init; }
		public JObject JoinRequest { get; init; } = new();
		public string SuggestedName { get; init; } = "";
		public string[] ExistingPacks { get; init; } = Array.Empty<string>();
		public string SuppressionKey { get; init; } = "";
		public string ServerLabel { get; init; } = "";
	}

	private const string s_modpackPrefsFilename = "modpack_prefs.json";
	private const string s_suppressedPromptsProperty = "suppressedRecommendedPrompts";
	private const int SW_SHOW = 5;
	private const int SW_RESTORE = 9;
	private const uint SWP_NOSIZE = 0x0001;
	private const uint SWP_NOMOVE = 0x0002;
	private const uint SWP_SHOWWINDOW = 0x0040;
	private static readonly IntPtr HWND_TOPMOST = new(-1);
	private static readonly IntPtr HWND_NOTOPMOST = new(-2);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(IntPtr hWnd);
	[DllImport("user32.dll")]
	private static extern bool BringWindowToTop(IntPtr hWnd);
	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();
	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
	[DllImport("user32.dll")]
	private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentThreadId();
	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

	private readonly object m_modpackLock = new();
	private readonly object m_promptPrefsLock = new();
	private PendingModpackRequest? m_pendingModpack;
	private bool m_modpackInstallRunning;
	private string m_modpackActiveRequestId = "";
	private CancellationTokenSource? m_modpackInstallCts;

	internal void SendModPacksList()
	{
		JArray packs = new(ModpackInstaller.GetInstalledPacks(m_gameDirectory));
		Send(new JObject { ["type"] = "modPacks", ["packs"] = packs });
	}

	private void HandleModpackNotice(int pid, string? rawUrl, bool required, JObject joinRequest)
	{
		if (m_shuttingDown || joinRequest == null)
			return;
		if (!ModpackInstaller.TryNormalizeUrl(rawUrl, out string url, out _))
		{
			SendStatus("This server requires a modpack, but its download link is invalid.", "error");
			return;
		}
		string suppressionKey = BuildPromptSuppressionKey(joinRequest);
		string serverLabel = BuildPromptServerLabel(joinRequest);

		JObject prompt;
		lock (m_modpackLock)
		{
			if (m_modpackInstallRunning)
			{
				LauncherLog.Info("[modpack] Ignoring required notice while an installation is running");
				return;
			}
			if (m_pendingModpack != null)
			{
				if (m_pendingModpack.ClientPid == pid && m_pendingModpack.Url.Equals(url, StringComparison.OrdinalIgnoreCase) && m_pendingModpack.Required == required)
					return;
				SendStatus("A modpack download prompt is already open.", "warning");
				return;
			}
			if (!required && !AreRecommendedModpackPromptsEnabled())
			{
				LauncherLog.Info("[modpack] Recommended modpack prompt suppressed by launcher setting for " + serverLabel);
				return;
			}
			if (!required && IsModpackPromptSuppressed(suppressionKey))
			{
				LauncherLog.Info("[modpack] Recommended modpack prompt suppressed for " + serverLabel);
				return;
			}

			bool supported = m_selectedGame == PVZGame.GW2;
			string[] existingPacks = supported ? ModpackInstaller.GetInstalledPacks(m_gameDirectory) : Array.Empty<string>();
			string suggested = supported ? ModpackInstaller.SuggestPackName(url, m_gameDirectory) : "";
			PendingModpackRequest pending = new()
			{
				Id = Guid.NewGuid().ToString("N"),
				Url = url,
				ClientPid = pid,
				Required = required,
				JoinRequest = (JObject)joinRequest.DeepClone(),
				SuggestedName = suggested,
				ExistingPacks = existingPacks,
				SuppressionKey = suppressionKey,
				ServerLabel = serverLabel
			};
			m_pendingModpack = pending;
			prompt = new JObject
			{
				["type"] = "modpackRequiredPrompt",
				["requestId"] = pending.Id,
				["url"] = url,
				["suggestedName"] = suggested,
				["existingPacks"] = new JArray(existingPacks),
				["supported"] = supported,
				["required"] = required,
				["mode"] = required ? "required" : "recommended",
				["game"] = m_selectedGame.ToString(),
				["serverAddress"] = ((string?)joinRequest["serverIP"]) ?? ""
			};
		}

		Send(prompt);
		SendStatus(required
			? "This server requires a modpack. Review the download prompt."
			: "This server recommends a modpack. You can install it now or continue without it.", "warning");
		BringLauncherToFront();
	}

	private void OnModpackDecline(JObject msg)
	{
		string requestId = ((string?)msg["requestId"]) ?? "";
		bool dontAsk = (bool)(msg["dontAsk"] ?? false);
		PendingModpackRequest? pending = null;
		lock (m_modpackLock)
		{
			if (m_modpackInstallRunning)
				return;
			if (m_pendingModpack == null || !m_pendingModpack.Id.Equals(requestId, StringComparison.Ordinal))
				return;
			pending = m_pendingModpack;
			m_pendingModpack = null;
		}
		if (pending != null && dontAsk && !pending.Required)
			SaveSuppressedModpackPrompt(pending);
		SendStatus("Modpack download skipped.", "info");
	}

	private void OnModpackSuppress(JObject msg)
	{
		string requestId = ((string?)msg["requestId"]) ?? "";
		PendingModpackRequest? pending;
		lock (m_modpackLock)
		{
			if (m_modpackInstallRunning)
				return;
			if (m_pendingModpack == null || !m_pendingModpack.Id.Equals(requestId, StringComparison.Ordinal))
				return;
			pending = m_pendingModpack;
		}
		if (pending.Required)
			return;
		SaveSuppressedModpackPrompt(pending);
		SendStatus("Recommended modpack prompts are now disabled for " + pending.ServerLabel + ".", "info");
	}

	private void OnModpackCancel(JObject msg)
	{
		string requestId = ((string?)msg["requestId"]) ?? "";
		CancellationTokenSource? cts = null;
		lock (m_modpackLock)
		{
			if (m_pendingModpack != null && m_pendingModpack.Id.Equals(requestId, StringComparison.Ordinal) && m_modpackInstallRunning)
				cts = m_modpackInstallCts;
		}
		if (cts != null)
		{
			try { cts.Cancel(); } catch { }
			SendStatus("Cancelling modpack installation...", "info");
		}
	}

	private void OnModpackInstall(JObject msg)
	{
		string requestId = ((string?)msg["requestId"]) ?? "";
		string mode = (((string?)msg["mode"]) ?? "new").Trim().ToLowerInvariant();
		string requestedName = (((string?)msg["packName"]) ?? "").Trim();

		PendingModpackRequest? pending;
		string packName;
		bool overwrite;
		CancellationTokenSource cts;

		lock (m_modpackLock)
		{
			if (m_pendingModpack == null || !m_pendingModpack.Id.Equals(requestId, StringComparison.Ordinal))
			{
				SendModpackRejected(requestId, "This modpack request is no longer active. Join the server again to retry.");
				return;
			}
			if (m_modpackInstallRunning)
			{
				SendModpackRejected(requestId, "A modpack installation is already in progress.");
				return;
			}
			pending = m_pendingModpack;
			if (m_selectedGame != PVZGame.GW2)
			{
				SendModpackRejected(requestId, "Automatic modpack installation is currently supported for Garden Warfare 2 only.");
				return;
			}
			if (mode != "new" && mode != "overwrite")
			{
				SendModpackRejected(requestId, "Unknown ModData install mode.");
				return;
			}
			if (!ModpackInstaller.TryNormalizePackName(requestedName, out packName, out string nameError))
			{
				SendModpackRejected(requestId, nameError);
				return;
			}
			overwrite = mode == "overwrite";
			string root = ModpackInstaller.GetModDataRoot(m_gameDirectory);
			string target = Path.Combine(root, packName);
			if (overwrite)
			{
				if (!Directory.Exists(target))
				{
					SendModpackRejected(requestId, "The ModData you chose to overwrite no longer exists.");
					return;
				}
				if (!pending.ExistingPacks.Contains(packName, StringComparer.OrdinalIgnoreCase))
				{
					SendModpackRejected(requestId, "That ModData is not available to overwrite.");
					return;
				}
			}
			else if (Directory.Exists(target))
			{
				SendModpackRejected(requestId, "A ModData with that name already exists. Choose a different name or overwrite it.");
				return;
			}

			cts = new CancellationTokenSource();
			m_modpackInstallRunning = true;
			m_modpackActiveRequestId = requestId;
			m_modpackInstallCts = cts;
		}

		Send(new JObject
		{
			["type"] = "modpackInstallAccepted",
			["requestId"] = requestId,
			["packName"] = packName,
			["mode"] = overwrite ? "overwrite" : "new"
		});
		_ = Task.Run(() => RunModpackInstallAsync(pending, packName, overwrite, cts));
	}

	private void SendModpackRejected(string requestId, string message)
	{
		Send(new JObject
		{
			["type"] = "modpackRejected",
			["requestId"] = requestId,
			["message"] = message
		});
		SendStatus("Modpack install could not start: " + message, "error");
	}

	private async Task RunModpackInstallAsync(PendingModpackRequest pending, string packName, bool overwrite, CancellationTokenSource cts)
	{
		string requestId = pending.Id;
		CancellationToken ct = cts.Token;
		try
		{
			if (!EnsureClientStopped(pending.ClientPid))
				throw new InvalidOperationException("The kicked game client is still running. Close it and try again.");
			if (overwrite && IsModPackInUse(packName))
				throw new InvalidOperationException($"The ModData '{packName}' is being used by a running game instance. Close that instance or choose a new ModData.");

			ct.ThrowIfCancellationRequested();
			string appDataDir = GetAppdataDir();
			string bundledLoaderDir = Path.Combine(AppContext.BaseDirectory, "ModLoader");
			ModLoaderSettings loaderSettings = LoadModLoaderSettings();
			ModpackInstallOutcome outcome = await ModpackInstaller.InstallAsync(
				m_gameDirectory,
				pending.Url,
				packName,
				overwrite,
				appDataDir,
				bundledLoaderDir,
				(stage, percent, indeterminate) =>
				{
					Send(new JObject
					{
						["type"] = "modpackProgress",
						["requestId"] = requestId,
						["packName"] = packName,
						["stage"] = stage,
						["percent"] = Math.Round(Math.Clamp(percent, 0, 100), 1),
						["indeterminate"] = indeterminate
					});
				},
				ct,
				loaderSettings).ConfigureAwait(false);

			JObject rejoin = (JObject)pending.JoinRequest.DeepClone();
			rejoin["useMods"] = true;
			rejoin["modPack"] = outcome.PackName;
			rejoin.Remove("modpackSourceUrl");

			lock (m_modpackLock)
			{
				if (m_modpackActiveRequestId == requestId)
				{
					m_modpackInstallRunning = false;
					m_modpackActiveRequestId = "";
					m_modpackInstallCts = null;
				}
				if (m_pendingModpack != null && m_pendingModpack.Id == requestId)
					m_pendingModpack = null;
			}

			LauncherLog.Info($"[modpack] Installed '{outcome.PackName}' from {outcome.SourceUrl} ({outcome.ModCount} mods, sha256={outcome.ArchiveSha256})");
			SendModPacksList();
			Send(new JObject
			{
				["type"] = "modpackInstalled",
				["requestId"] = requestId,
				["packName"] = outcome.PackName,
				["sourceUrl"] = outcome.SourceUrl,
				["modCount"] = outcome.ModCount,
				["installedAtUtc"] = outcome.InstalledAtUtc
			});
			SendStatus($"Modpack '{outcome.PackName}' installed and selected. Rejoining the server...", "success");

			await Task.Delay(350, CancellationToken.None).ConfigureAwait(false);
			if (!m_shuttingDown)
			{
				LauncherLog.Info("[modpack] Auto-rejoining server with the newly installed modpack");
				OnJoin(rejoin, force: true);
			}
		}
		catch (OperationCanceledException)
		{
			lock (m_modpackLock)
			{
				if (m_modpackActiveRequestId == requestId)
				{
					m_modpackInstallRunning = false;
					m_modpackActiveRequestId = "";
					m_modpackInstallCts = null;
				}
				if (m_pendingModpack != null && m_pendingModpack.Id == requestId)
					m_pendingModpack = null;
			}
			Send(new JObject { ["type"] = "modpackCancelled", ["requestId"] = requestId });
			SendStatus("Modpack installation cancelled.", "info");
		}
		catch (Exception ex)
		{
			LauncherLog.Exception("[modpack] Installation failed", ex);
			lock (m_modpackLock)
			{
				if (m_modpackActiveRequestId == requestId)
				{
					m_modpackInstallRunning = false;
					m_modpackActiveRequestId = "";
					m_modpackInstallCts = null;
				}
			}
			string message = string.IsNullOrWhiteSpace(ex.Message) ? "The modpack could not be installed." : ex.Message;
			Send(new JObject { ["type"] = "modpackError", ["requestId"] = requestId, ["message"] = message });
			SendStatus("Modpack installation failed: " + message, "error");
		}
		finally
		{
			cts.Dispose();
		}
	}

	private bool EnsureClientStopped(int pid)
	{
		if (pid <= 0)
			return true;
		DateTime deadline = DateTime.UtcNow.AddSeconds(7);
		bool killed = false;
		while (DateTime.UtcNow < deadline)
		{
			bool tracked;
			lock (m_instanceLock)
				tracked = m_instances.ContainsKey(pid);
			if (!tracked)
				return true;
			if (!killed)
			{
				lock (m_instanceLock)
				{
					if (m_instances.TryGetValue(pid, out GameInstance? inst))
					{
						try { inst.Kill(); } catch { }
					}
				}
				killed = true;
			}
			Thread.Sleep(100);
		}
		lock (m_instanceLock)
			return !m_instances.ContainsKey(pid);
	}

	private bool IsModPackInUse(string packName)
	{
		lock (m_instanceLock)
		{
			return m_instanceModPacks.Any(kv =>
				m_instances.ContainsKey(kv.Key)
				&& kv.Value.Equals(packName, StringComparison.OrdinalIgnoreCase));
		}
	}

	private bool AreRecommendedModpackPromptsEnabled()
	{
		try
		{
			return (bool?)(LoadSavedLauncherSettings()["showRecommendedModpackPrompts"]) ?? true;
		}
		catch
		{
			return true;
		}
	}

	private ModLoaderSettings LoadModLoaderSettings()
	{
		JObject settings = LoadSavedLauncherSettings();
		return new ModLoaderSettings
		{
			MaxCasFileSize = (string?)settings["modLoaderMaxCasFileSize"] ?? ModLoaderSettings.DefaultMaxCasFileSize,
			MaxThreads = (int?)settings["modLoaderMaxThreads"] ?? ModLoaderSettings.DefaultMaxThreads,
			LowerThreadPriority = (bool?)settings["modLoaderLowerThreadPriority"] ?? ModLoaderSettings.DefaultLowerThreadPriority
		};
	}

	private string BuildPromptSuppressionKey(JObject joinRequest)
	{
		string mode = (((string?)joinRequest["joinConnectionMode"]) ?? "Direct").Trim().ToLowerInvariant();
		string server = (((string?)joinRequest["serverIP"]) ?? "").Trim().ToLowerInvariant();
		string sidePort = (joinRequest["sidetunnelPort"] ?? "").ToString().Trim();
		string material;
		if (mode == "relay")
		{
			string relayPreset = (((string?)joinRequest["joinRelayPreset"]) ?? "").Trim().ToLowerInvariant();
			string relayAddress = (((string?)joinRequest["joinRelayAddress"]) ?? "").Trim().ToLowerInvariant();
			string relayKey = (((string?)joinRequest["joinRelayKey"]) ?? "").Trim();
			material = $"relay|{m_selectedGame}|{relayPreset}|{relayAddress}|{relayKey}|{sidePort}";
		}
		else
		{
			material = $"direct|{m_selectedGame}|{server}|{sidePort}";
		}
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
		return Convert.ToHexString(hash).ToLowerInvariant();
	}

	private static string BuildPromptServerLabel(JObject joinRequest)
	{
		string mode = (((string?)joinRequest["joinConnectionMode"]) ?? "Direct").Trim();
		if (mode.Equals("Relay", StringComparison.OrdinalIgnoreCase))
		{
			string relay = ((string?)joinRequest["joinRelayAddress"]) ?? "";
			if (string.IsNullOrWhiteSpace(relay))
				relay = ((string?)joinRequest["joinRelayServerName"]) ?? "Relay";
			return "Relay " + relay;
		}
		string server = (((string?)joinRequest["serverIP"]) ?? "").Trim();
		string sidePort = (joinRequest["sidetunnelPort"] ?? "").ToString().Trim();
		if (string.IsNullOrEmpty(server))
			return "server";
		return string.IsNullOrEmpty(sidePort) || sidePort == "0" ? server : server + ":" + sidePort;
	}

	private HashSet<string> LoadSuppressedPromptKeys()
	{
		HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
		lock (m_promptPrefsLock)
		{
			try
			{
				string path = Path.Combine(GetAppdataDir(), s_modpackPrefsFilename);
				if (!File.Exists(path))
					return keys;
				JObject root = JObject.Parse(File.ReadAllText(path));
				if (root[s_suppressedPromptsProperty] is JObject suppressed)
				{
					foreach (JProperty property in suppressed.Properties())
						keys.Add(property.Name);
				}
			}
			catch (Exception ex)
			{
				LauncherLog.Warn("[modpack] Failed to read prompt preferences: " + ex.Message);
			}
		}
		return keys;
	}

	private bool IsModpackPromptSuppressed(string key)
	{
		if (string.IsNullOrEmpty(key))
			return false;
		return LoadSuppressedPromptKeys().Contains(key);
	}

	private void SaveSuppressedModpackPrompt(PendingModpackRequest pending)
	{
		if (string.IsNullOrEmpty(pending.SuppressionKey))
			return;
		lock (m_promptPrefsLock)
		{
			try
			{
				string path = Path.Combine(GetAppdataDir(), s_modpackPrefsFilename);
				JObject root = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
				JObject suppressed = root[s_suppressedPromptsProperty] as JObject ?? new JObject();
				suppressed[pending.SuppressionKey] = new JObject
				{
					["server"] = pending.ServerLabel,
					["modpackUrl"] = pending.Url,
					["savedAtUtc"] = DateTime.UtcNow.ToString("o")
				};
				root[s_suppressedPromptsProperty] = suppressed;
				File.WriteAllText(path, root.ToString(Newtonsoft.Json.Formatting.Indented));
				LauncherLog.Info("[modpack] Saved recommended prompt opt-out for " + pending.ServerLabel);
			}
			catch (Exception ex)
			{
				LauncherLog.Exception("[modpack] Failed to save prompt preferences", ex);
			}
		}
	}

	private void BringLauncherToFront()
	{
		var window = m_window;
		if (window == null)
			return;
		try
		{
			if (TrayIcon != null)
				((dynamic)TrayIcon).Visible = false;
		}
		catch { }
		if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
			return;

		IntPtr hwnd;
		try { hwnd = window.WindowHandle; }
		catch { return; }
		if (hwnd == IntPtr.Zero)
			return;

		_ = Task.Run(async () =>
		{
			for (int attempt = 0; attempt < 3; attempt++)
			{
				if (m_shuttingDown)
					return;
				try
				{
					window.SetMinimized(false);
					ShowWindow(hwnd, SW_RESTORE);
					ShowWindow(hwnd, SW_SHOW);
					SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
					IntPtr foreground = GetForegroundWindow();
					uint foregroundThread = foreground != IntPtr.Zero ? GetWindowThreadProcessId(foreground, out _) : 0;
					uint currentThread = GetCurrentThreadId();
					bool attached = foregroundThread != 0
						&& foregroundThread != currentThread
						&& AttachThreadInput(currentThread, foregroundThread, true);
					try
					{
						BringWindowToTop(hwnd);
						SetForegroundWindow(hwnd);
					}
					finally
					{
						if (attached)
							AttachThreadInput(currentThread, foregroundThread, false);
					}
				}
				catch { }
				await Task.Delay(attempt == 0 ? 150 : 300);
			}
			await Task.Delay(1200);
			try
			{
				if (!m_shuttingDown)
					SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
			}
			catch { }
		});
	}

	internal void CancelModpackInstall()
	{
		CancellationTokenSource? cts;
		lock (m_modpackLock)
			cts = m_modpackInstallCts;
		try { cts?.Cancel(); } catch { }
	}
}
