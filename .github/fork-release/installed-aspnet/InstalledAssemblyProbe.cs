using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class StartupHook
{
    // Observe the real test host. The VSTest controller also inherits startup hooks.
    public static void Initialize()
    {
        if (Assembly.GetEntryAssembly()?.GetName().Name != "testhost")
            return;

        var watched = new HashSet<string>
        {
            Environment.GetEnvironmentVariable("FOREVER_TEST_ASSEMBLY")!,
            Environment.GetEnvironmentVariable("FOREVER_PRODUCT_ASSEMBLY")!,
            "System.Private.CoreLib"
        };
        var observations = new HashSet<string>();
        object sync = new object();
        void Observe(Assembly item)
        {
            if (!item.IsDynamic && watched.Contains(item.GetName().Name!) && item.Location.Length != 0)
                lock (sync) { observations.Add(item.Location); }
        }
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Observe(e.LoadedAssembly);
        foreach (var item in AppDomain.CurrentDomain.GetAssemblies()) Observe(item);
        AppDomain.CurrentDomain.ProcessExit += (_, __) =>
        {
            string[] loaded;
            lock (sync) { loaded = observations.ToArray(); }
            var output = loaded.Select(path =>
            {
                using var input = File.OpenRead(path);
                return new { path, sha256 = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant() };
            });
            var dir = Environment.GetEnvironmentVariable("FOREVER_TEST_RECEIPTS")!;
            File.WriteAllText(Path.Combine(dir, "testhost-" + Environment.ProcessId + ".json"),
                JsonSerializer.Serialize(output));
        };
    }
}
