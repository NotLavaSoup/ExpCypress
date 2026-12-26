#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CypressLauncher;

/// <summary>
/// GW1 December EA update added anti-cheat to PVZ.Main_Win64_Retail.exe.
/// The launcher bundles the pre-EAAC files in GW1_PreEAAC/.
///
/// Overlay model (avoids deleting/moving updated Activation files in a way
/// that could lose them on frequent open/close cycles):
///   * GW1.PreEAAC.exe / GW1.PreEAAC.par are copied into the game directory and
///     intentionally left there (never deleted by the launcher).
///   * While a GW1 process is running the updated Activation.dll /
///     Activation64.dll are renamed to *.disable (not deleted); old versions
///     are copied into place, together with old Core\ActivationUI.exe.
///   * When the last GW1 instance exits, old Activation*.dll / ActivationUI.exe
///     are deleted and the updated files are renamed back from *.disable.
///   * Legacy VC++ 2010 runtime and Qt4 support DLLs missing from a newer EA
///     install are restored from the bundle and intentionally left in place
///     (x86 runtime/Qt in Core, x64 runtime in the game root).
/// </summary>
public partial class MessageHandler
{
	private const string GW1CompatBundleDirName = "GW1_PreEAAC";

	private static readonly string[] s_gw1ActivationDlls =
	{
		Path.Combine("Core", "Activation.dll"),
		Path.Combine("Core", "Activation64.dll")
	};

	private static readonly string s_gw1ActivationUi = Path.Combine("Core", "ActivationUI.exe");
	private static readonly string s_gw1OldExe = "GW1.PreEAAC.exe";
	private static readonly string s_gw1OldPar = "GW1.PreEAAC.par";

	// The pre-EAAC Activation layer was built against the VC++ 2010 runtime and
	// Qt4. Updated EA installs (especially on other servers) may no longer ship
	// these old support DLLs, causing GW1.PreEAAC.exe to fail with
	// "MSVCP100.dll was not found". Keep the full legacy Core dependency set in
	// the bundle and restore any missing files before launching.
	private static readonly string[] s_gw1LegacyCoreFileNames =
	{
		"msvcp100.dll",
		"msvcr100.dll",
		"libeay32.dll",
		"ssleay32.dll",
		"phonon4.dll",
		"QtCore4.dll",
		"QtGui4.dll",
		"QtNetwork4.dll",
		"QtWebKit4.dll",
		"QtXml4.dll",
		"QtXmlPatterns4.dll"
	};

	private static readonly string[] s_gw1LegacyRootRuntimeFileNames =
	{
		"msvcp100.dll",
		"msvcr100.dll"
	};

	private const string GW1LegacyRuntime64DirName = "Runtime64";

	private static readonly object s_gw1CompatLock = new();
	private static int s_gw1CompatRefCount;
	private static bool s_gw1CompatOverlayActive;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

	private static string? Gw1GetLongPath(string? path)
	{
		if (string.IsNullOrEmpty(path)) return null;
		try
		{
			var sb = new StringBuilder(1024);
			uint len = GetLongPathNameW(path, sb, (uint)sb.Capacity);
			if (len > 0 && len < sb.Capacity) return sb.ToString();
		}
		catch { }
		return path;
	}

	/// <summary>
	/// The pre-EAAC executable can spawn Core\ActivationUI.exe as a helper and
	/// a forced/quick stop may leave that helper alive; it then locks
	/// ActivationUI.exe and prevents cleanup. Only kill helpers belonging to
	/// this game directory.
	/// </summary>
	private static void KillGw1ActivationHelpers(string gameDirectory)
	{
		string expected = Gw1GetLongPath(Path.GetFullPath(Path.Combine(gameDirectory, s_gw1ActivationUi))) ?? "";
		foreach (var proc in Process.GetProcessesByName("ActivationUI"))
		{
			try
			{
				string? exe = proc.MainModule?.FileName;
				string? longExe = Gw1GetLongPath(exe);
				if (!string.IsNullOrEmpty(longExe)
					&& string.Equals(longExe, expected, StringComparison.OrdinalIgnoreCase))
				{
					try { proc.Kill(); proc.WaitForExit(2000); } catch { }
				}
			}
			catch { }
			finally { proc.Dispose(); }
		}
	}

	private static void DeleteGw1ActivationUi(string gameDirectory)
	{
		string uiPath = Path.Combine(gameDirectory, s_gw1ActivationUi);
		for (int i = 0; i < 12; i++)
		{
			if (!File.Exists(uiPath)) return;
			try { File.Delete(uiPath); return; } catch { }
			KillGw1ActivationHelpers(gameDirectory);
			Thread.Sleep(150);
		}
		try { if (File.Exists(uiPath)) File.Delete(uiPath); } catch { }
	}

	private static bool IsGw1CompatBundleUsable()
	{
		string bundleDir = Path.Combine(AppContext.BaseDirectory, GW1CompatBundleDirName);
		return File.Exists(Path.Combine(bundleDir, s_gw1OldExe));
	}

	private static void EnsureGw1BundleFile(string source, string destination, bool replaceIfDifferentSize)
	{
		if (!File.Exists(source))
			throw new FileNotFoundException("GW1 pre-EAAC bundle is missing " + Path.GetFileName(Path.GetDirectoryName(source)) + "\\" + Path.GetFileName(source), source);
		bool shouldCopy = !File.Exists(destination);
		if (!shouldCopy && replaceIfDifferentSize)
		{
			try { shouldCopy = new FileInfo(destination).Length != new FileInfo(source).Length; }
			catch { }
		}
		if (!shouldCopy) return;
		Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
		File.Copy(source, destination, overwrite: true);
	}

	private static void EnsureGw1LegacySupportFiles(string bundleDir, string gameDirectory)
	{
		foreach (string name in s_gw1LegacyCoreFileNames)
		{
			string src = Path.Combine(bundleDir, "Core", name);
			string dst = Path.Combine(gameDirectory, "Core", name);
			// The VC++ 2010 runtime is architecture-specific and must match the
			// bundled 32-bit ActivationUI/ActivationX86 files; replace any stale
			// wrong-architecture copy. Qt support files are only added if absent.
			bool isRuntime = name.Equals("msvcp100.dll", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("msvcr100.dll", StringComparison.OrdinalIgnoreCase);
			EnsureGw1BundleFile(src, dst, replaceIfDifferentSize: isRuntime);
		}

		// GW1.PreEAAC.exe and Activation64.dll are x64. They need the x64 VC++
		// runtime in the game root (the 32-bit runtime in Core cannot serve them).
		foreach (string name in s_gw1LegacyRootRuntimeFileNames)
		{
			string src = Path.Combine(bundleDir, GW1LegacyRuntime64DirName, name);
			string dst = Path.Combine(gameDirectory, name);
			EnsureGw1BundleFile(src, dst, replaceIfDifferentSize: true);
		}
	}

	private static string Gw1DisablePath(string path) => path + ".disable";

	private static void Gw1Retry(Action action, int attempts = 6)
	{
		for (int i = 0; ; i++)
		{
			try
			{
				action();
				return;
			}
			catch (IOException) when (i + 1 < attempts) { Thread.Sleep(120); }
			catch (UnauthorizedAccessException) when (i + 1 < attempts) { Thread.Sleep(120); }
		}
	}

	private static bool Gw1IsOldActivationFile(string bundleFile, string gameFile)
	{
		try
		{
			if (!File.Exists(gameFile) || !File.Exists(bundleFile)) return false;
			return new FileInfo(gameFile).Length == new FileInfo(bundleFile).Length;
		}
		catch { return false; }
	}

	/// <summary>
	/// Ensure the updated Activation files are back in place and old files are
	/// removed. GW1.PreEAAC.* are deliberately kept in the game directory.
	/// </summary>
	private static void RestoreGw1CompatBaselineLocked(string gameDirectory)
	{
		string bundleDir = Path.Combine(AppContext.BaseDirectory, GW1CompatBundleDirName);
		KillGw1ActivationHelpers(gameDirectory);

		foreach (string rel in s_gw1ActivationDlls)
		{
			string path = Path.Combine(gameDirectory, rel);
			string disabled = Gw1DisablePath(path);
			string oldBundle = Path.Combine(bundleDir, rel);

			if (File.Exists(path))
			{
				// Only delete the pre-EAAC Activation DLL; if the updated one is
				// already in place (or someone restored it), leave it alone.
				if (Gw1IsOldActivationFile(oldBundle, path))
				{
					try { Gw1Retry(() => File.Delete(path)); } catch { }
				}
			}

			if (File.Exists(disabled) && (!File.Exists(path) || Gw1IsOldActivationFile(oldBundle, path)))
			{
				try { Gw1Retry(() => File.Move(disabled, path, overwrite: true)); } catch { }
			}
		}

		DeleteGw1ActivationUi(gameDirectory);
	}

	private static void ApplyGw1CompatOverlayLocked(string gameDirectory)
	{
		string bundleDir = Path.Combine(AppContext.BaseDirectory, GW1CompatBundleDirName);
		KillGw1ActivationHelpers(gameDirectory);

		// Normalize any state left behind by a crash / interrupted close: if a
		// *.disable exists, bring the updated DLLs back first, then overlay.
		bool anyDisabled = false;
		foreach (string rel in s_gw1ActivationDlls)
			if (File.Exists(Gw1DisablePath(Path.Combine(gameDirectory, rel)))) anyDisabled = true;
		if (anyDisabled) RestoreGw1CompatBaselineLocked(gameDirectory);

		// Pre-EAAC executable + par: copied in and intentionally left there.
		foreach (string name in new[] { s_gw1OldExe, s_gw1OldPar })
		{
			string src = Path.Combine(bundleDir, name);
			string dst = Path.Combine(gameDirectory, name);
			if (File.Exists(src)) File.Copy(src, dst, overwrite: true);
		}

		// Disable the updated Activation DLLs by suffix instead of deleting them.
		foreach (string rel in s_gw1ActivationDlls)
		{
			string path = Path.Combine(gameDirectory, rel);
			string disabled = Gw1DisablePath(path);
			if (File.Exists(path) && !File.Exists(disabled))
			{
				try { Gw1Retry(() => File.Move(path, disabled)); } catch { }
			}
		}

		// Old Activation files the pre-EAAC executable actually loads.
		foreach (string rel in s_gw1ActivationDlls)
		{
			string src = Path.Combine(bundleDir, rel);
			string dst = Path.Combine(gameDirectory, rel);
			if (File.Exists(src))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
				File.Copy(src, dst, overwrite: true);
			}
		}
		string oldUi = Path.Combine(bundleDir, s_gw1ActivationUi);
		if (File.Exists(oldUi))
		{
			string dstUi = Path.Combine(gameDirectory, s_gw1ActivationUi);
			Directory.CreateDirectory(Path.GetDirectoryName(dstUi)!);
			File.Copy(oldUi, dstUi, overwrite: true);
		}

		// Restore any legacy runtime/Qt files that the updated EA install no
		// longer ships. These files are intentionally left in the game directory.
		EnsureGw1LegacySupportFiles(bundleDir, gameDirectory);
	}

	/// <summary>Call before launching a GW1 process.</summary>
	private void AcquireGw1CompatOverlay()
	{
		lock (s_gw1CompatLock)
		{
			if (m_selectedGame != PVZGame.GW1) return;
			if (s_gw1CompatOverlayActive)
			{
				s_gw1CompatRefCount++;
				return;
			}

			if (!IsGw1CompatBundleUsable()) return;
			bool hasDisable = File.Exists(Gw1DisablePath(Path.Combine(m_gameDirectory, s_gw1ActivationDlls[0])))
				|| File.Exists(Gw1DisablePath(Path.Combine(m_gameDirectory, s_gw1ActivationDlls[1])));
			// Old-layout directories (without the updated retail exe and without
			// a leftover *.disable from our overlay) run PVZ.PreEAAC.exe directly.
			if (!hasDisable && !File.Exists(Path.Combine(m_gameDirectory, "PVZ.Main_Win64_Retail.exe")))
				return;

			try
			{
				ApplyGw1CompatOverlayLocked(m_gameDirectory);
				s_gw1CompatOverlayActive = true;
				s_gw1CompatRefCount = 1;
				SendStatus("GW1: pre-EAAC compatibility files applied temporarily.", "info");
			}
			catch (Exception ex)
			{
				try { RestoreGw1CompatBaselineLocked(m_gameDirectory); } catch { }
				s_gw1CompatOverlayActive = false;
				s_gw1CompatRefCount = 0;
				SendStatus("GW1 compatibility overlay failed: " + ex.Message, "error");
			}
		}
	}

	/// <summary>Restore updated Activation DLLs when the last GW1 instance exits.</summary>
	private void ReleaseGw1CompatOverlay()
	{
		lock (s_gw1CompatLock)
		{
			if (!s_gw1CompatOverlayActive) return;
			s_gw1CompatRefCount--;
			if (s_gw1CompatRefCount > 0) return;

			s_gw1CompatOverlayActive = false;
			s_gw1CompatRefCount = 0;
			try { RestoreGw1CompatBaselineLocked(m_gameDirectory); } catch { }
		}
	}

	/// <summary>
	/// A very fast kill can leave the ActivationUI helper holding dinput8 for a
	/// few seconds after our synchronous retries. Keep trying in the background,
	/// but never delete a freshly copied DLL belonging to a new instance.
	/// </summary>
	private void ScheduleDinput8Cleanup(string dllPath, PVZGame capturedGame)
	{
		Task.Run(async () =>
		{
			for (int i = 0; i < 30; i++)
			{
				await Task.Delay(500);
				bool sameGameRunning = false;
				string gameName = capturedGame.ToString();
				lock (m_instanceLock)
				{
					foreach (var inst in m_instances.Values)
					{
						if (inst.Game == gameName) { sameGameRunning = true; break; }
					}
				}
				if (sameGameRunning) return;
				try
				{
					if (File.Exists(dllPath)) File.Delete(dllPath);
					if (!File.Exists(dllPath)) return;
				}
				catch { }
			}
		});
	}
}
