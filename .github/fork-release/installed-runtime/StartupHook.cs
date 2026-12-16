using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

internal static class StartupHook
{
    public static void Initialize()
    {
        string? receipt = Environment.GetEnvironmentVariable("FOREVER_TEST_RECEIPTS");
        if (receipt == null) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            string? expectedTests = Environment.GetEnvironmentVariable("FOREVER_TEST_ASSEMBLY");
            if (!assemblies.Any(a => a.GetName().Name == expectedTests)) return;
            var files = new List<string>();
            foreach (Assembly assembly in assemblies)
                if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location)) files.Add(assembly.Location);
            using (Process process = Process.GetCurrentProcess())
                foreach (ProcessModule module in process.Modules)
                    files.Add(module.FileName);
            File.WriteAllText(Path.Combine(receipt, $"{Environment.ProcessId}.json"),
                JsonSerializer.Serialize(new { framework = Environment.Version.ToString(), corelib = typeof(object).Assembly.Location,
                    entry = Assembly.GetEntryAssembly()?.GetName().Name, files = files.Distinct().OrderBy(x => x) }));
        };
    }
}
