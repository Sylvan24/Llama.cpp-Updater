using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace LlamaUpdater;

record RuntimeFingerprint(string Digest, Dictionary<string, string> Files);
record CudaDll(string Name, string FileVersion, Version? ComponentVersion);

static class CudaRuntime
{
    static readonly Regex RuntimeName = new(
        @"^(?:cudart64_\d+|cublas(?:Lt)?64_\d+|nvrtc(?:-builtins)?64_[\da-z_]+|nvJitLink_\d+)\.dll$",
        RegexOptions.IgnoreCase);

    // From the SHA-256-verified official CUDA asset for b13043, also published for b12977.
    static readonly RuntimeFingerprint Known135 = new(
        "sha256:c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba",
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["cudart64_13.dll"] = "16AB35D8150B6105B7E49DA264D360DB4ECE090157AD48D226C1DC7254136008",
            ["cublas64_13.dll"] = "DB5A1D5A0ED0EF126E005FC7449D3584353AAEB8739A18D716FE74BE1254A3DA",
            ["cublasLt64_13.dll"] = "CA478E1EA932F883EF4FC284F8F33D910079DF4E77F9A2EC38D9B4387795F96F"
        });

    public static bool IsRuntimeFile(string name) => RuntimeName.IsMatch(name);

    public static string[] RequiredFiles(int major) =>
        [$"cudart64_{major}.dll", $"cublas64_{major}.dll", $"cublasLt64_{major}.dll"];

    public static CudaDll[] Inventory(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.dll").Where(path => IsRuntimeFile(Path.GetFileName(path)))
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase).Select(Inspect).ToArray()
            : [];

    static CudaDll Inspect(string path)
    {
        var name = Path.GetFileName(path);
        var info = FileVersionInfo.GetVersionInfo(path);
        var version = info.FileVersion ?? "版本资源缺失";
        Version? component = null;
        var suffix = Regex.Match(name, @"_(\d+)\.dll$", RegexOptions.IgnoreCase);
        if (suffix.Success && int.TryParse(suffix.Groups[1].Value, out int major))
        {
            if (info.FileMajorPart == major)
                component = new Version(major, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            else if (info.FileMajorPart == 6 && info.FileMinorPart == 14 && info.FileBuildPart == 11 &&
                     info.FilePrivatePart / 1000 == major)
                component = new Version(major, info.FilePrivatePart % 1000 / 10, info.FilePrivatePart % 10);
        }
        return new(name, version, component);
    }

    public static RuntimeFingerprint? Reference(Package package, RuntimeFingerprint? installed)
    {
        if (package.Runtime.Digest is not { } digest) return null;
        var candidate = new[] { installed, Known135 }
            .FirstOrDefault(fingerprint => digest.Equals(fingerprint?.Digest, StringComparison.OrdinalIgnoreCase));
        return candidate is not null &&
               candidate.Files.Keys.All(name => Path.GetFileName(name) == name && IsRuntimeFile(name)) &&
               RequiredFiles(package.Cuda.Major).All(name => candidate.Files.ContainsKey(name))
            ? candidate : null;
    }
}
