#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Photino.NET;

namespace CypressLauncher;

internal static class Program
{
	private static readonly bool s_isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
	internal static string? WebView2DataDirectory { get; private set; }

	[DllImport("kernel32.dll")]
	private static extern bool AttachConsole(int dwProcessId);
	[DllImport("kernel32.dll")]
	private static extern bool FreeConsole();
	private const int ATTACH_PARENT_PROCESS = -1;

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
	private const int SW_HIDE = 0;
	private const int SW_SHOW = 5;

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern uint GetShortPathName(string lpszLongPath, System.Text.StringBuilder lpszShortPath, uint cchBuffer);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int vKey);
	private const int VK_MENU = 0x12;

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
	[DllImport("shcore.dll")]
	private static extern int GetDpiForMonitor(IntPtr hMon, int dpiType, out uint dpiX, out uint dpiY);
	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
	private const uint SWP_NOMOVE = 0x0002;
	private const uint SWP_NOZORDER = 0x0004;

	private static void ApplyPhysicalSize(PhotinoWindow window, int logicalW, int logicalH)
	{
		var hwnd = window.WindowHandle;
		var mon = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
		GetDpiForMonitor(mon, 0, out uint dpiX, out _);
		int physW = (int)Math.Round(logicalW * dpiX / 96.0);
		int physH = (int)Math.Round(logicalH * dpiX / 96.0);
		Console.Error.WriteLine($"[debug] dpi={dpiX} phys={physW}x{physH}");
		SetWindowPos(hwnd, IntPtr.Zero, 0, 0, physW, physH, SWP_NOMOVE | SWP_NOZORDER);
	}

	[STAThread]
	private static void Main(string[] args)
	{
		LauncherLog.Initialize(args);
		LauncherLog.Info("Main entered");
		try
		{
			// ensure working directory is the app folder (start menu shortcuts set it to system32)
			Environment.CurrentDirectory = AppContext.BaseDirectory;
			LauncherLog.Info("CurrentDirectory set to: " + Environment.CurrentDirectory);

			if (args.Length > 0)
			{
				AttachConsole(ATTACH_PARENT_PROCESS);
				// print a newline so output starts on a fresh line after the prompt
				Console.WriteLine();
				Environment.ExitCode = PatchCli.Run(args);
				LauncherLog.Info("Patch CLI exiting with code " + Environment.ExitCode);
				FreeConsole();
				return;
			}

#if WINDOWS
			SetCurrentProcessExplicitAppUserModelID("CypressLauncher.App");
			LauncherLog.Info("AppUserModelID set");
#endif

			LauncherLog.Info("Creating MessageHandler...");
			var handler = new MessageHandler();
			LauncherLog.Info("Building embedded launcher HTML...");
			string html = ResourceBuilder.BuildHtml(Assembly.GetExecutingAssembly());
			LauncherLog.Info($"Launcher HTML built: {html.Length} chars");
			string iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "cypressicons", "ico", "Burbank-CypressIcon.ico");
			LauncherLog.Info($"Icon path exists={File.Exists(iconPath)}: {iconPath}");

			IDisposable? trayCleanup = null;
#if WINDOWS
			trayCleanup = SetupWindowsTray(handler, iconPath);
			LauncherLog.Info("Windows tray initialized");
#endif

			// Photino's default WebView2 data path goes through the user profile and
			// becomes invalid for non-ASCII Windows user names. Use an ASCII-safe,
			// version-scoped user data folder instead. Do not set the process-wide
			// WEBVIEW2_USER_DATA_FOLDER variable: the embedded EA login creates its
			// own WebView2 environment on another STA thread and would inherit it.
			string webView2DataDir = GetWebView2DataDirectory();
			WebView2DataDirectory = webView2DataDir;
			LauncherLog.Info("Using WebView2 data directory: " + webView2DataDir);

			LauncherLog.Info("Creating PhotinoWindow...");
			var window = new PhotinoWindow()
				.SetTitle("Cypress Launcher")
				.SetSize(1280, 800)
				.SetMinSize(900, 600)
				.Center()
				.SetResizable(true)
				.SetContextMenuEnabled(false)
				.SetDevToolsEnabled(true)
				.SetFileSystemAccessEnabled(false)
				.SetGrantBrowserPermissions(false)
				.SetTemporaryFilesPath(webView2DataDir)
				.SetLogVerbosity(2);

			if (File.Exists(iconPath))
				window.SetIconFile(iconPath);
			LauncherLog.Info("PhotinoWindow configured");

			window.RegisterWebMessageReceivedHandler(handler.HandleMessage);
			LauncherLog.Info("Registered web message handler");

			window.RegisterWindowCreatedHandler((_, _) =>
			{
				float scale = window.ScreenDpi / 96f;
				Console.Error.WriteLine($"[debug] ScreenDpi={window.ScreenDpi} scale={scale} size={window.Size}");
				LauncherLog.Info($"Window created: ScreenDpi={window.ScreenDpi}, scale={scale}, size={window.Size}, handle={window.WindowHandle}");
				ApplyPhysicalSize(window, 1280, 800);
				window.Center();
			});

#if WINDOWS
			SetupWindowsWindowHooks(window, handler);
#endif

			// Legacy versions wrote per-launch HTML files next to the executable.
			foreach (var stale in Directory.GetFiles(AppContext.BaseDirectory, "cypress_launcher_*.html"))
				try { File.Delete(stale); } catch { }

			// Reuse a content-addressed HTML file in the user temp directory. This
			// avoids ERR_FILE_NOT_FOUND from read-only install directories,
			// antivirus quarantine, and multiple instances deleting a shared file.
			string tempHtml = PrepareLauncherHtml(html);
			LauncherLog.Info($"Prepared launcher HTML: {tempHtml}");
			LauncherLog.Info($"Launcher HTML state: exists={File.Exists(tempHtml)}, bytes={(File.Exists(tempHtml) ? new FileInfo(tempHtml).Length : -1)}, asciiPath={IsAsciiPath(tempHtml)}");
			try
			{
				window.Load(tempHtml);
				LauncherLog.Info("window.Load returned");
			}
			catch (Exception ex)
			{
				LauncherLog.Exception("window.Load failed", ex);
				throw;
			}
			StartHtmlLivenessChecks(tempHtml);
			window.WaitForClose();
			LauncherLog.Info("WaitForClose returned");

			handler.KillAllInstances();
			trayCleanup?.Dispose();
			LauncherLog.Info("Main completed normally");
		}
		catch (Exception ex)
		{
			LauncherLog.Exception("Fatal error in Main", ex);
			Console.Error.WriteLine("Fatal error: " + ex);
#if WINDOWS
			WindowsMessageBox("Fatal error:\n" + ex.ToString() + "\n\nDiagnostic log:\n" + LauncherLog.LogPath, "Cypress Launcher Error");
#endif
		}
	}

	private static void StartHtmlLivenessChecks(string tempHtml)
	{
		_ = System.Threading.Tasks.Task.Run(async () =>
		{
			try
			{
				for (int i = 0; i < 3; i++)
				{
					await System.Threading.Tasks.Task.Delay(2000);
					bool exists = File.Exists(tempHtml);
					long bytes = exists ? new FileInfo(tempHtml).Length : -1;
					LauncherLog.Info($"HTML liveness check #{i + 1}: exists={exists}, bytes={bytes}");
				}
			}
			catch (Exception ex)
			{
				LauncherLog.Exception("HTML liveness check failed", ex);
			}
		});
	}

	private static string GetLauncherCacheVersion()
	{
		var assembly = Assembly.GetExecutingAssembly();
		string tag = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
			?? assembly.GetName().Version?.ToString()
			?? "unknown";
		var builder = new System.Text.StringBuilder(tag.Length);
		foreach (char c in tag)
			builder.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_');
		return builder.ToString().Trim('_');
	}

	private static bool IsAsciiPath(string value)
	{
		foreach (char c in value)
			if (c > 0x7F) return false;
		return true;
	}

	private static string SanitizeAsciiTag(string value)
	{
		var builder = new System.Text.StringBuilder(value.Length);
		foreach (char c in value)
			builder.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_');
		return builder.ToString().Trim('_');
	}

	private static string GetAsciiUserTag()
	{
		string name = Environment.UserName ?? "";
		if (name.Length > 0 && IsAsciiPath(name))
		{
			string sanitized = SanitizeAsciiTag(name);
			if (sanitized.Length > 0) return sanitized;
		}
		string raw = (Environment.UserDomainName ?? "") + "\\" + name;
		string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(raw))).Substring(0, 12).ToLowerInvariant();
		return "user_" + hash;
	}

	private static string? TryGetShortPath(string path)
	{
		try
		{
			var buffer = new System.Text.StringBuilder(1024);
			uint length = GetShortPathName(path, buffer, (uint)buffer.Capacity);
			if (length > 0 && length < buffer.Capacity)
				return buffer.ToString();
		}
		catch { }
		return null;
	}

	private static string GetWebView2DataDirectory()
	{
		string version = GetLauncherCacheVersion();
		string userTag = GetAsciiUserTag();
		var baseDirectories = new System.Collections.Generic.List<string>();
		LauncherLog.Info($"Resolving WebView2 data directory (version={version}, userTag={userTag})");

		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (!string.IsNullOrWhiteSpace(localAppData))
		{
			baseDirectories.Add(localAppData);
			string? shortPath = TryGetShortPath(localAppData);
			if (!string.IsNullOrWhiteSpace(shortPath)) baseDirectories.Add(shortPath);
		}
		string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
		if (!string.IsNullOrWhiteSpace(commonAppData)) baseDirectories.Add(commonAppData);
		string publicDir = Environment.GetEnvironmentVariable("PUBLIC") ?? "";
		if (!string.IsNullOrWhiteSpace(publicDir)) baseDirectories.Add(publicDir);
		string commonDocuments = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
		if (!string.IsNullOrWhiteSpace(commonDocuments))
		{
			string? publicParent = Path.GetDirectoryName(commonDocuments);
			if (!string.IsNullOrWhiteSpace(publicParent)) baseDirectories.Add(publicParent);
		}

		foreach (string baseDirectory in baseDirectories)
		{
			if (!IsAsciiPath(baseDirectory))
			{
				LauncherLog.Warn("Skipping non-ASCII WebView2 data directory base: " + baseDirectory);
				continue;
			}
			string dir = Path.Combine(baseDirectory, "CypressLauncher", "WebView2", userTag, version);
			try
			{
				Directory.CreateDirectory(dir);
				string probe = Path.Combine(dir, ".write_test_" + Guid.NewGuid().ToString("N"));
				File.WriteAllText(probe, "");
				File.Delete(probe);
				LauncherLog.Info("WebView2 data directory selected: " + dir);
				return dir;
			}
			catch (Exception ex)
			{
				LauncherLog.Warn($"WebView2 data directory candidate failed: {dir} -> {ex.GetType().Name}: {ex.Message}");
			}
		}

		// Last resort: keep the WebView2 data folder versioned under the user temp dir.
		string fallback = Path.Combine(Path.GetTempPath(), "CypressLauncher", "WebView2", userTag, version);
		Directory.CreateDirectory(fallback);
		LauncherLog.Warn("Using fallback WebView2 data directory: " + fallback);
		return fallback;
	}

	private static string PrepareLauncherHtml(string html)
	{
		byte[] content = System.Text.Encoding.UTF8.GetBytes(html);
		string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
		// Namespace the cache by the launcher's informational version (version + build
		// commit) so different launcher builds never share the same HTML file.
		string version = GetLauncherCacheVersion();
		string userTag = GetAsciiUserTag();
		var directories = new System.Collections.Generic.List<string>();

		// WebView2/Photino may fail to load a file from a non-ASCII path (common
		// with Chinese Windows user names). Prefer ASCII-safe cache locations,
		// and only use the temp directory if its full path is ASCII.
		string tempDir = Path.Combine(Path.GetTempPath(), "CypressLauncher", version);
		if (IsAsciiPath(tempDir)) directories.Add(tempDir);

		string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (!string.IsNullOrWhiteSpace(localAppData) && IsAsciiPath(localAppData))
			directories.Add(Path.Combine(localAppData, "CypressLauncher", "Html", userTag, version));

		string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
		if (!string.IsNullOrWhiteSpace(commonAppData))
			directories.Add(Path.Combine(commonAppData, "CypressLauncher", "Html", userTag, version));

		string publicDir = Environment.GetEnvironmentVariable("PUBLIC") ?? "";
		if (!string.IsNullOrWhiteSpace(publicDir))
			directories.Add(Path.Combine(publicDir, "CypressLauncher", "Html", userTag, version));

		if (IsAsciiPath(AppContext.BaseDirectory))
			directories.Add(Path.Combine(AppContext.BaseDirectory, "LauncherHtmlCache", version));

		// Last resort: keep the legacy temp path even when it is non-ASCII.
		directories.Add(tempDir);

		Exception? lastError = null;
		foreach (string dir in directories)
		{
			try
			{
				Directory.CreateDirectory(dir);
				string path = Path.Combine(dir, "cypress_launcher_" + hash + ".html");

				try
				{
					if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
					{
						LauncherLog.Info($"Launcher HTML cache hit (asciiPath={IsAsciiPath(path)}): {path}");
						return path;
					}
				}
				catch { }

				string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
				try
				{
					File.WriteAllBytes(staging, content);
					File.Move(staging, path, true);
					LauncherLog.Info($"Launcher HTML cache written (asciiPath={IsAsciiPath(path)}): {path}");
					return path;
				}
				finally
				{
					try { if (File.Exists(staging)) File.Delete(staging); } catch { }
				}
			}
			catch (Exception ex)
			{
				lastError = ex;
				LauncherLog.Warn($"Launcher HTML cache directory failed: {dir} -> {ex.GetType().Name}: {ex.Message}");
			}
		}
		throw new IOException("Could not prepare an ASCII-safe launcher HTML cache file.", lastError);
	}

#if WINDOWS
	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static void WindowsMessageBox(string text, string caption)
	{
		System.Windows.Forms.MessageBox.Show(text, caption);
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static IDisposable SetupWindowsTray(MessageHandler handler, string iconPath)
	{
		var trayIcon = new System.Windows.Forms.NotifyIcon();
		if (File.Exists(iconPath))
			trayIcon.Icon = new System.Drawing.Icon(iconPath);
		trayIcon.Text = "Cypress Launcher";
		trayIcon.Visible = false;

		var trayMenu = new System.Windows.Forms.ContextMenuStrip();
		trayMenu.Items.Add("Show Cypress Launcher", null, (_, _) =>
		{
			trayIcon.Visible = false;
			if (handler.Window == null) return;
			ShowWindow(handler.Window.WindowHandle, SW_SHOW);
			handler.Window.SetMinimized(false);
		});
		trayMenu.Items.Add("-");
		trayMenu.Items.Add("Exit", null, (_, _) =>
		{
			trayIcon.Visible = false;
			trayIcon.Dispose();
			handler.KillAllInstances();
			Environment.Exit(0);
		});
		trayIcon.ContextMenuStrip = trayMenu;
		trayIcon.DoubleClick += (_, _) =>
		{
			trayIcon.Visible = false;
			if (handler.Window == null) return;
			ShowWindow(handler.Window.WindowHandle, SW_SHOW);
			handler.Window.SetMinimized(false);
		};

		handler.TrayIcon = trayIcon;
		return new TrayCleanup(trayIcon);
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static void SetupWindowsWindowHooks(PhotinoWindow window, MessageHandler handler)
	{
		// alt+f4 -> actually close, X button -> minimize to tray
		window.WindowClosing += (_, _) =>
		{
			bool altHeld = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
			LauncherLog.Info("WindowClosing: altHeld=" + altHeld);
			if (altHeld)
			{
				// fire deregisters in background, give them up to 1.5s, then hard exit
				var deregTask = System.Threading.Tasks.Task.Run(() => handler.DeregisterAllHeartbeats());
				deregTask.Wait(TimeSpan.FromMilliseconds(1500));
				handler.KillAllInstances(skipHeartbeatShutdown: true);
				Environment.Exit(0);
				return false;
			}
			ShowWindow(window.WindowHandle, SW_HIDE);
			if (handler.TrayIcon != null)
				((dynamic)handler.TrayIcon).Visible = true;
			return true;
		};
	}

	private sealed class TrayCleanup : IDisposable
	{
		private readonly System.Windows.Forms.NotifyIcon _icon;
		public TrayCleanup(System.Windows.Forms.NotifyIcon icon) => _icon = icon;
		[System.Runtime.Versioning.SupportedOSPlatform("windows")]
		public void Dispose()
		{
			_icon.Visible = false;
			_icon.Dispose();
		}
	}
#endif
}
