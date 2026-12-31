using Frosty.Core;
using Frosty.ModSupport;
using FrostySdk;
using FrostySdk.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Cypress.ModLoader
{
    public sealed class LoaderJob
    {
        public string GameDir { get; set; }
        public string RuntimeDir { get; set; }
        public string ModRoot { get; set; }
        public string ModPackName { get; set; }
        public string WorkDir { get; set; }
        public string LogPath { get; set; }
        public string[] Mods { get; set; }
        public int MaxThreads { get; set; } = -1;
        public string MaxCasFileSize { get; set; } = "1GB";
        public bool LowerThreadPriority { get; set; } = true;
    }

    internal static class Program
    {
        private const string ProfileKey = "GW2.Main_Win64_Retail";
        private static ModLoaderLogger s_logger;
        private static string s_runtimeDir;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length < 1)
            {
                Console.Error.WriteLine("Usage: CypressModLoader.exe <job.json>");
                return 2;
            }

            LoaderJob job;
            try
            {
                job = JsonConvert.DeserializeObject<LoaderJob>(File.ReadAllText(args[0], Encoding.UTF8));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Invalid job file: " + ex.Message);
                return 2;
            }

            if (job == null)
            {
                Console.Error.WriteLine("Empty job file.");
                return 2;
            }

            s_runtimeDir = string.IsNullOrWhiteSpace(job.RuntimeDir)
                ? AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')
                : Path.GetFullPath(job.RuntimeDir).TrimEnd('\\');

            s_logger = new ModLoaderLogger(job.LogPath);
            try
            {
                Directory.SetCurrentDirectory(s_runtimeDir);
                string thirdParty = Path.Combine(s_runtimeDir, "ThirdParty");
                if (Directory.Exists(thirdParty))
                    SetDllDirectory(thirdParty);
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

                ValidateJob(job);

                s_logger.Log("Configuring Frosty loader");
                string configPath = Path.Combine(job.WorkDir, "loader_config.json");
                File.WriteAllText(configPath, BuildConfig(job).ToString(Formatting.Indented), new UTF8Encoding(false));
                s_logger.Log("Loader options: MaxCasFileSize=" + job.MaxCasFileSize
                    + ", MaxThreads=" + (job.MaxThreads == -1 ? "-1 (unlimited)" : job.MaxThreads.ToString())
                    + ", LowerThreadPriority=" + (job.LowerThreadPriority ? "true" : "false"));

                Frosty.Core.App.Logger = s_logger;

                PluginManager pluginManager = new PluginManager(s_logger, PluginManagerType.ModManager);
                Frosty.Core.App.PluginManager = pluginManager;
                ProfilesLibrary.Initialize(pluginManager.Profiles);
                if (!ProfilesLibrary.Initialize(ProfileKey))
                    throw new InvalidOperationException("Frosty profile " + ProfileKey + " is unavailable.");

                TypeLibrary.Initialize();
                if (TypeLibrary.GetSdkVersion() == 0)
                    throw new InvalidOperationException("Frosty GW2 SDK (PVZ2SDK) could not be loaded.");

                Config.Load(configPath);
                if (!Config.Current.Games.ContainsKey(ProfileKey))
                    throw new InvalidOperationException("Frosty configuration did not contain the GW2 profile.");

                pluginManager.Initialize();

                FileSystem fs = new FileSystem(job.GameDir);
                foreach (FileSystemSource source in ProfilesLibrary.Sources)
                    fs.AddSource(source.Path, source.SubDirs);
                fs.Initialize(null);

                string[] mods = job.Mods.Select(m => m.Replace('/', '\\').TrimStart('\\')).ToArray();
                s_logger.Log("Loading " + mods.Length + " mod(s) for ModData " + job.ModPackName);
                FrostyModExecutor executor = new FrostyModExecutor { SkipGameLaunch = true };
                int result = executor.Run(fs, CancellationToken.None, s_logger, job.ModRoot, job.ModPackName, "", mods);
                if (result != 0)
                {
                    s_logger.Fail("Frosty loader returned error code " + result + ".");
                    return 3;
                }

                s_logger.Complete("ModData built successfully.");
                return 0;
            }
            catch (Exception ex)
            {
                s_logger.LogError("ModData build failed: {0}", ex);
                s_logger.Fail(ex.Message);
                return 3;
            }
        }

        private static void ValidateJob(LoaderJob job)
        {
            if (string.IsNullOrWhiteSpace(job.GameDir) || !Directory.Exists(job.GameDir))
                throw new InvalidOperationException("Game directory is missing.");
            if (string.IsNullOrWhiteSpace(job.ModRoot) || !Directory.Exists(job.ModRoot))
                throw new InvalidOperationException("Mod staging directory is missing.");
            if (string.IsNullOrWhiteSpace(job.ModPackName) || job.ModPackName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("ModData name is invalid.");
            if (string.IsNullOrWhiteSpace(job.WorkDir))
                throw new InvalidOperationException("Work directory is missing.");
            Directory.CreateDirectory(job.WorkDir);
            if (job.Mods == null || job.Mods.Length == 0)
                throw new InvalidOperationException("No mods were supplied.");
            if (string.IsNullOrWhiteSpace(job.MaxCasFileSize))
                job.MaxCasFileSize = "1GB";
            job.MaxCasFileSize = job.MaxCasFileSize.Trim().ToUpperInvariant();
            if (job.MaxCasFileSize != "1GB" && job.MaxCasFileSize != "512MB" && job.MaxCasFileSize != "256MB")
                throw new InvalidOperationException("MaxCasFileSize must be 1GB, 512MB, or 256MB.");
            if (job.MaxThreads == 0)
                job.MaxThreads = 1;
            if (job.MaxThreads < -1 || job.MaxThreads > 128)
                throw new InvalidOperationException("MaxThreads must be -1 (unlimited) or between 1 and 128.");

            string root = Path.GetFullPath(job.ModRoot).TrimEnd('\\') + "\\";
            foreach (string mod in job.Mods)
            {
                if (string.IsNullOrWhiteSpace(mod))
                    throw new InvalidOperationException("Empty mod filename.");
                string full = Path.GetFullPath(Path.Combine(job.ModRoot, mod));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Mod path escapes the staging directory: " + mod);
                if (!File.Exists(full))
                    throw new InvalidOperationException("Mod file is missing: " + mod);
                string ext = Path.GetExtension(full);
                if (!ext.Equals(".fbmod", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".fbcollection", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unsupported mod file type: " + mod);
            }
        }

        private static JObject BuildConfig(LoaderJob job)
        {
            return new JObject
            {
                ["Games"] = new JObject
                {
                    [ProfileKey] = new JObject
                    {
                        ["GamePath"] = job.GameDir,
                        ["BookmarkDb"] = "[Asset Bookmarks]|[Legacy Bookmarks]",
                        ["Options"] = new JObject
                        {
                            ["MaxModApplyThreads"] = job.MaxThreads,
                            ["LowerModApplyThreadPriority"] = job.LowerThreadPriority,
                            ["MaxCasFileSize"] = job.MaxCasFileSize
                        },
                        ["Packs"] = new JObject()
                    }
                },
                ["GlobalOptions"] = new JObject
                {
                    ["MaxModApplyThreads"] = job.MaxThreads,
                    ["MaxCasFileSize"] = job.MaxCasFileSize,
                    ["LowerModApplyThreadPriority"] = job.LowerThreadPriority
                }
            };
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            string name = args.Name.Contains(",") ? args.Name.Substring(0, args.Name.IndexOf(',')) : args.Name;
            try
            {
                if (name.Equals("EbxClasses", StringComparison.OrdinalIgnoreCase))
                    return Assembly.LoadFrom(Path.Combine(s_runtimeDir, "Profiles", ProfilesLibrary.SDKFilename + ".dll"));

                if (name.StartsWith("SharpDX", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Newtonsoft", StringComparison.OrdinalIgnoreCase))
                {
                    string thirdParty = Path.Combine(s_runtimeDir, "ThirdParty", name + ".dll");
                    if (File.Exists(thirdParty))
                        return Assembly.LoadFrom(thirdParty);
                }

                if (Frosty.Core.App.PluginManager != null)
                {
                    Assembly plugin = Frosty.Core.App.PluginManager.GetPluginAssembly(name);
                    if (plugin != null)
                        return plugin;
                }

                string pluginPath = Path.Combine(s_runtimeDir, "Plugins", name + ".dll");
                if (File.Exists(pluginPath))
                    return Assembly.LoadFrom(pluginPath);
            }
            catch
            {
            }
            return null;
        }
    }
}
