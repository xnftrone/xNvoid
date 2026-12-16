using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace XNvoid.Core;

internal static class RuntimeExtractor
{
    public static string RuntimeDirectory { get; private set; } = "";
    public static string AgentX64Path { get; private set; } = "";
    public static string AgentX86Path { get; private set; } = "";
    public static string HelperX86Path { get; private set; } = "";

    private static readonly string BaseAppData =
        Environment.GetEnvironmentVariable("XNVOID_DATA_DIR") is { Length: > 0 } customDir
            ? Path.GetFullPath(customDir)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "xNvoid");

    public static string DataDirectory => BaseAppData;

    public static void Initialize()
    {
        Directory.CreateDirectory(BaseAppData);

        byte[] x64Bytes = LoadResource("xNvoid.Agent.x64.dll");
        byte[] x86Bytes = LoadResource("xNvoid.Agent.x86.dll");
        byte[] helperBytes = LoadResource("xNvoid.Helper.x86.exe");

        // Content-addressed folder so updates never collide with an in-use DLL
        using var sha = SHA256.Create();
        sha.TransformBlock(x64Bytes, 0, x64Bytes.Length, null, 0);
        sha.TransformBlock(x86Bytes, 0, x86Bytes.Length, null, 0);
        sha.TransformFinalBlock(helperBytes, 0, helperBytes.Length);
        string hashTag = Convert.ToHexString(sha.Hash!)[..12].ToLowerInvariant();

        string runtimeRoot = Path.Combine(BaseAppData, "runtime");
        RuntimeDirectory = Path.Combine(runtimeRoot, hashTag);
        Directory.CreateDirectory(RuntimeDirectory);

        AgentX64Path = EnsureWritten(Path.Combine(RuntimeDirectory, "xNvoid.Agent.x64.dll"), x64Bytes);
        AgentX86Path = EnsureWritten(Path.Combine(RuntimeDirectory, "xNvoid.Agent.x86.dll"), x86Bytes);
        HelperX86Path = EnsureWritten(Path.Combine(RuntimeDirectory, "xNvoid.Helper.x86.exe"), helperBytes);

        // Best-effort cleanup of older unused runtime cache folders
        try
        {
            foreach (string dir in Directory.GetDirectories(runtimeRoot))
            {
                if (!string.Equals(Path.GetFileName(dir), hashTag, StringComparison.OrdinalIgnoreCase))
                {
                    try { Directory.Delete(dir, true); } catch { /* Still in use, skip */ }
                }
            }
        }
        catch { }
    }

    private static byte[] LoadResource(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(logicalName);
        if (stream != null)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        // Fallback during local dev/test runs if next to binary or in build/
        string localCandidate = Path.Combine(AppContext.BaseDirectory, logicalName);
        if (File.Exists(localCandidate)) return File.ReadAllBytes(localCandidate);

        string buildCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "build", logicalName));
        if (File.Exists(buildCandidate)) return File.ReadAllBytes(buildCandidate);

        throw new FileNotFoundException($"Missing embedded native component: {logicalName}");
    }

    private static string EnsureWritten(string targetPath, byte[] expected)
    {
        if (File.Exists(targetPath))
        {
            try
            {
                var info = new FileInfo(targetPath);
                if (info.Length == expected.Length) return targetPath;
            }
            catch { }
        }

        string tmp = targetPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(tmp, expected);
        try
        {
            File.Move(tmp, targetPath, true);
        }
        catch
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            if (!File.Exists(targetPath)) throw;
        }
        return targetPath;
    }
}
