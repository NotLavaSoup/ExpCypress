#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace CypressLauncher;

public static class PatchManager
{
	private static readonly object s_patchLock = new();

	public static bool IsWine()
	{
		if (Environment.GetEnvironmentVariable("WINELOADERNOEXEC") != null) return true;
		if (Environment.GetEnvironmentVariable("WINE_DIST") != null) return true;
		try
		{
			using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Wine");
			if (key != null) return true;
		}
		catch { }
		return false;
	}

	public static bool EnsurePatched(
		MessageHandler.PVZGame game,
		string gameDirectory,
		string sourceExeName,
		string patchedExeName,
		Action<string, string> sendStatus)
	{
		string gameDir = Path.GetFullPath(gameDirectory);
		string patchedPath = Path.Combine(gameDir, patchedExeName);
		if (File.Exists(patchedPath))
			return true;

		lock (s_patchLock)
		{
			if (File.Exists(patchedPath))
				return true;

			sendStatus("Creating patched executable (this might take a while)...", "info");

			string sourcePath = Path.Combine(gameDir, sourceExeName);
			if (!File.Exists(sourcePath))
			{
				sendStatus("Game executable not found.", "error");
				return false;
			}

			string launcherDir = AppContext.BaseDirectory;
			string courgettePath = Path.Combine(launcherDir, "courgette.exe");
			string patchName = game + ".patch";
			string patchPath = Path.Combine(launcherDir, patchName);
			if (!File.Exists(courgettePath) || !File.Exists(patchPath))
			{
				sendStatus("Patcher files are missing. Verify courgette.exe and " + patchName + " are in the launcher's folder.", "error");
				return false;
			}

			string courgetteCmd = game == MessageHandler.PVZGame.BFN ? "-applybsdiff" : "-apply";
			bool wine = IsWine();

			// Avoid ShellExecute/runas for the common writable-directory case. It is
			// both faster (no UAC prompt) and avoids the elevation path/resolution
			// bug seen when the launcher is extracted under a non-ASCII directory.
			if (wine || CanWriteDirectory(gameDir))
			{
				return RunCourgetteAndReport(
					courgettePath, courgetteCmd, sourcePath, patchPath, patchedPath, gameDir,
					elevated: false, sendStatus);
			}

			// The game directory needs elevation. ShellExecute's "runas" path
			// resolution is fragile with non-ASCII directories, so stage the small
			// patcher executable and patch data in an ASCII-only directory first,
			// then run it with absolute paths.
			string? stagingDir = TryCreateAsciiStagingDirectory();
			try
			{
				string stagedCourgette = courgettePath;
				string stagedPatch = patchPath;
				string workingDirectory = launcherDir;
				if (stagingDir != null)
				{
					stagedCourgette = Path.Combine(stagingDir, "courgette.exe");
					stagedPatch = Path.Combine(stagingDir, patchName);
					File.Copy(courgettePath, stagedCourgette, overwrite: true);
					File.Copy(patchPath, stagedPatch, overwrite: true);
					workingDirectory = stagingDir;
					LauncherLog.Info("Patch tools staged to ASCII directory: " + stagingDir);
				}

				return RunCourgetteAndReport(
					stagedCourgette, courgetteCmd, sourcePath, stagedPatch, patchedPath, workingDirectory,
					elevated: true, sendStatus);
			}
			catch (Exception ex)
			{
				sendStatus("Failed to prepare patcher: " + ex.Message, "error");
				return false;
			}
			finally
			{
				if (stagingDir != null)
				{
					try { Directory.Delete(stagingDir, recursive: true); } catch { }
				}
			}
		}
	}

	private static bool RunCourgetteAndReport(
		string courgettePath,
		string courgetteCmd,
		string sourcePath,
		string patchPath,
		string patchedPath,
		string workingDirectory,
		bool elevated,
		Action<string, string> sendStatus)
	{
		var startInfo = new ProcessStartInfo
		{
			FileName = courgettePath,
			Arguments = $"{courgetteCmd} \"{sourcePath}\" \"{patchPath}\" \"{patchedPath}\"",
			WorkingDirectory = workingDirectory,
			Verb = elevated ? "runas" : "",
			UseShellExecute = elevated,
			CreateNoWindow = !elevated,
			RedirectStandardOutput = !elevated,
			RedirectStandardError = !elevated,
			WindowStyle = ProcessWindowStyle.Hidden
		};

		try
		{
			LauncherLog.Info($"Running courgette (elevated={elevated}, workingDir={workingDirectory}, exe={courgettePath})");
			var process = Process.Start(startInfo);
			if (process == null)
			{
				sendStatus("Failed to start courgette: process was not created.", "error");
				return false;
			}

			string stdout = "";
			string stderr = "";
			if (!elevated)
			{
				var stdoutTask = process.StandardOutput.ReadToEndAsync();
				var stderrTask = process.StandardError.ReadToEndAsync();
				process.WaitForExit();
				stdout = stdoutTask.GetAwaiter().GetResult();
				stderr = stderrTask.GetAwaiter().GetResult();
			}
			else
			{
				process.WaitForExit();
			}

			if (process.ExitCode != 0)
			{
				string detail = (stderr + "\n" + stdout).Trim();
				if (detail.Length > 400) detail = detail.Substring(0, 400);
				LauncherLog.Warn($"Courgette failed (code=0x{process.ExitCode:X}): {detail}");
				sendStatus("Patcher failed (Code: " + process.ExitCode.ToString("X") + ")", "error");
				return false;
			}
			if (!File.Exists(patchedPath))
			{
				sendStatus("Patcher reported success but did not create " + Path.GetFileName(patchedPath) + ".", "error");
				return false;
			}
			return true;
		}
		catch (Exception ex)
		{
			LauncherLog.Exception("Failed to start courgette", ex);
			sendStatus("Failed to start courgette: " + ex.Message, "error");
			return false;
		}
	}

	private static bool CanWriteDirectory(string directory)
	{
		try
		{
			string probe = Path.Combine(directory, ".cypress_write_test_" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N"));
			using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool IsAsciiPath(string value)
	{
		foreach (char c in value)
			if (c > 0x7F) return false;
		return true;
	}

	private static string? TryCreateAsciiStagingDirectory()
	{
		var roots = new List<string?>
		{
			Path.GetTempPath(),
			Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
			Environment.GetEnvironmentVariable("PUBLIC"),
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			AppContext.BaseDirectory
		};
		foreach (string? root in roots)
		{
			if (string.IsNullOrWhiteSpace(root) || !IsAsciiPath(root)) continue;
			try
			{
				string dir = Path.Combine(root, "CypressLauncher", "patch-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
				Directory.CreateDirectory(dir);
				return dir;
			}
			catch { }
		}
		return null;
	}

	public static bool TryParseGame(string value, out MessageHandler.PVZGame game)
	{
		switch (value.Trim().ToLowerInvariant())
		{
		case "gw1":
		case "gardenwarfare":
		case "gardenwarfare1":
			game = MessageHandler.PVZGame.GW1;
			return true;
		case "gw2":
		case "gardenwarfare2":
			game = MessageHandler.PVZGame.GW2;
			return true;
		case "bfn":
		case "gw3":
		case "neighborville":
			game = MessageHandler.PVZGame.BFN;
			return true;
		default:
			game = default;
			return false;
		}
	}

	internal static bool SameFileContentsSafe(string leftPath, string rightPath)
	{
		try
		{
			return SameFileContents(leftPath, rightPath);
		}
		catch
		{
			return false;
		}
	}

	private static bool SameFileContents(string leftPath, string rightPath)
	{
		var leftInfo = new FileInfo(leftPath);
		var rightInfo = new FileInfo(rightPath);
		if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
			return false;

		using FileStream left = File.OpenRead(leftPath);
		using FileStream right = File.OpenRead(rightPath);
		for (int leftByte = left.ReadByte(), rightByte = right.ReadByte();
			leftByte != -1 && rightByte != -1;
			leftByte = left.ReadByte(), rightByte = right.ReadByte())
		{
			if (leftByte != rightByte)
				return false;
		}

		return true;
	}
}
