using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;

using StardewModdingAPI.Mobile;

namespace StardewModdingAPI.AndroidRuntime.Plugins;

/// <summary>
/// 从 <c>ExternalFilesDir/ModFixes</c> 目录加载 mod 修复插件（由管理器安装到启动器目录）。
/// 必须在 mod 加载（RunInteractively）之前调用，插件才能抢先注册回调。
/// 约定：文件重命名为 *.dll.disabled 即禁用（*.dll 通配不匹配）；API 版本不匹配的插件显式跳过。
/// </summary>
internal static class ModFixPluginLoader
{
    private static readonly HashSet<string> SkippedDataDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "QuickSaves",
        "RollingBackups",
        "rolling",
        "morning_hold",
        "Presets",
        "Backups",
        "Cache",
        "Logs"
    };

    public static void LoadPlugins(IMobileFixRegistry registry)
    {
        var monitor = SCore.Instance.SMAPIMonitor;
        string dir = Path.Combine(EarlyConstants.ExternalFilesDir, "ModFixes");
        if (!Directory.Exists(dir))
            return;

        List<string> dlls = DiscoverPluginDlls(dir);
        dlls.Sort(StringComparer.OrdinalIgnoreCase);

        int loaded = 0;
        int failed = 0;
        foreach (string dll in dlls)
        {
            try
            {
                var asm = Assembly.LoadFrom(dll);
                string? pluginDir = Path.GetDirectoryName(dll);

                foreach (var type in asm.GetTypes())
                {
                    if (type.IsAbstract || !typeof(IMobileFixPlugin).IsAssignableFrom(type))
                        continue;

                    var plugin = (IMobileFixPlugin)Activator.CreateInstance(type)!;
                    if (plugin.ApiVersion != registry.ApiVersion)
                    {
                        failed++;
                        monitor.Log($"Skipped mod fix plugin {asm.GetName().Name}: requires API v{plugin.ApiVersion}, current v{registry.ApiVersion}", LogLevel.Warn);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(pluginDir) && registry is ModFixPluginHost manager)
                        manager.SetPluginDirectory(plugin, pluginDir);

                    plugin.Init(registry);
                    loaded++;
                    monitor.Log($"Loaded mod fix plugin: {asm.GetName().Name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                monitor.Log($"Failed to load mod fix plugin {dll}: {ex.GetLogSummary()}", LogLevel.Error);
            }
        }
        monitor.Log($"Mod fix plugins loaded: {loaded}, failed/skipped: {failed}");
    }

    internal static List<string> DiscoverPluginDlls(string root)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current, "*.dll"))
                    results.Add(file);
            }
            catch { }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(current))
                {
                    string name = Path.GetFileName(subDir);
                    if (name.StartsWith('.') || SkippedDataDirectories.Contains(name))
                        continue;
                    pending.Push(subDir);
                }
            }
            catch { }
        }
        return results;
    }
}
