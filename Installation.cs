using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaUpdater;

record BuildInfo(string Output, string? Tag);
record Installed(string Tag, string Cuda, Dictionary<string, string> Hashes, RuntimeFingerprint? Runtime = null);
record State(Installed? Installed);
/// <summary>Journal of an in-flight file swap. Old files are parked in the transaction folder until the swap commits.</summary>
record Journal(Guid Id, string[] Names, string[] Parked);
record HashEntry(long Size, long Ticks, string Hash);

sealed class Installation
{
    static readonly Regex ManagedName = new(
        @"^(?:(?:llama(?:-[a-z0-9_-]+)?|ggml(?:-[a-z0-9_-]+)?|mtmd|rpc-server|libomp(?:140\.x86_64)?|cudart64_\d+|cublas(?:Lt)?64_\d+|nvrtc(?:-builtins)?64_[\da-z_]+|nvJitLink_\d+)\.(?:exe|dll))$", RegexOptions.IgnoreCase);
    static readonly string[] Required = ["llama-cli.exe", "llama-server.exe", "ggml-cuda.dll"];
    static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    readonly string root, storage, statePath, hashCachePath;
    readonly ConcurrentDictionary<string, HashEntry> hashCache = new(StringComparer.OrdinalIgnoreCase);

    public Installation(string root)
    {
        this.root = Path.GetFullPath(root);
        storage = Path.Combine(this.root, ".llama-updater");
        statePath = Path.Combine(storage, "state.json");
        hashCachePath = Path.Combine(storage, "hashes.json");
        try
        {
            if (Read<Dictionary<string, HashEntry>>(hashCachePath) is { } saved)
                foreach (var (name, entry) in saved) hashCache[name] = entry;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public string Root => root;
    string Transaction(Guid id) => Path.Combine(storage, "txn-" + id.ToString("N"));

    /// <summary>Folders left behind by the backup feature of earlier versions.</summary>
    public string[] LegacyBackups() => Directory.Exists(storage)
        ? Directory.EnumerateDirectories(storage, "backup-*").Where(path => !IsLink(path)).ToArray() : [];

    static async Task<string> Run(string folder, string program, string argument)
    {
        var start = new ProcessStartInfo(Path.Combine(folder, program), argument)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["PATH"] = Environment.SystemDirectory;
        using var process = Process.Start(start) ?? throw new IOException($"无法启动 {program}。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            throw new IOException($"{program} {argument} 验证超时。");
        }
        var output = ((await stdout) + "\n" + (await stderr)).Trim();
        if (process.ExitCode != 0) throw new IOException($"{program} {argument} 退出码为 0x{process.ExitCode:X8}。\n{output}");
        return output;
    }

    public static async Task<BuildInfo> ReadBuild(string folder, string program = "llama-cli.exe")
    {
        var output = await Run(folder, program, "--version");
        var match = Regex.Match(output, @"(?im)\bbuild\s+(\d+)|^\s*version:\s*(\d+)\s*(?=\()");
        var number = match.Success ? (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) : null;
        return new(output, number is null ? null : "b" + number);
    }

    public async Task<string[]> MissingScriptOptions(string staged)
    {
        var scripts = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".bat" or ".cmd" or ".ps1")
            .Where(path => new FileInfo(path).Length <= 1024 * 1024 && !IsLink(path))
            .Select(File.ReadAllText)
            .Where(script => script.Contains("llama-server", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (scripts.Length == 0) return [];
        var help = await Run(staged, "llama-server.exe", "--help");
        var known = Regex.Matches(help, @"(?<![\w-])--[\w-]+").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var used = scripts.SelectMany(script =>
            Regex.Matches(script, @"(?<![\w-])--[a-zA-Z][\w-]+").Select(m => m.Value));
        return used.Distinct().Where(option => !known.Contains(option)).Order().ToArray();
    }

    static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    FileStream Lock()
    {
        Directory.CreateDirectory(storage);
        if (IsLink(storage)) throw new IOException("更新器工作目录是链接，无法安全使用。");
        try { return File.Open(Path.Combine(storage, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new IOException("此目录正在被另一个更新器操作。"); }
    }

    public void Recover()
    {
        if (!Directory.Exists(storage)) return;
        using var held = Lock();
        RecoverLocked();
    }

    /// <summary>Finishes or undoes a swap that was interrupted (power loss, crash), and removes scratch folders.</summary>
    void RecoverLocked()
    {
        foreach (var folder in Directory.EnumerateDirectories(storage, "txn-*"))
        {
            if (IsLink(folder)) continue;
            var journal = Read<Journal>(Path.Combine(folder, "journal.json"));
            if (journal is not null && !File.Exists(Path.Combine(folder, "committed")))
                Undo(journal, folder);
            Clean(folder);
        }
        foreach (var path in Directory.EnumerateDirectories(storage, "work-*"))
        {
            if (Guid.TryParseExact(Path.GetFileName(path)[5..], "N", out _)) Clean(path);
        }
    }

    public RuntimeFingerprint? MatchingRuntime(Package package, CancellationToken token = default)
    {
        var reference = CudaRuntime.Reference(package, Read<State>(statePath)?.Installed?.Runtime);
        if (reference is null) return null;
        foreach (var (name, expected) in reference.Files)
        {
            token.ThrowIfCancellationRequested();
            var path = Target(name);
            if (!File.Exists(path) || !CachedHash(path).Equals(expected, StringComparison.OrdinalIgnoreCase)) return null;
        }
        SaveHashCache();
        return reference;
    }

    public async Task<string> Verify()
    {
        var cliTask = ReadBuild(root);
        var serverTask = ReadBuild(root, Required[1]);
        var cli = await cliTask;
        var server = await serverTask;
        if (cli.Tag is null || cli.Tag != server.Tag) throw new IOException("本地 CLI 与 Server 报告的构建号无法确认一致。");
        var installed = Read<State>(statePath)?.Installed;
        if (installed is null) return $"{cli.Output}\n\nCLI 与 Server 均报告 {cli.Tag}。此安装没有更新器生成的文件校验记录。";
        await Task.Run(() =>
        {
            if (installed.Tag != cli.Tag) throw new IOException($"本地构建 {cli.Tag} 与安装记录 {installed.Tag} 不一致。");
            Parallel.ForEach(installed.Hashes, new ParallelOptions { MaxDegreeOfParallelism = 4 }, pair =>
            {
                var path = Target(pair.Key);
                if (!File.Exists(path) || !pair.Value.Equals(Hash(path), StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"文件与安装记录不一致。\n{pair.Key}");
            });
        });
        return $"{cli.Output}\n\nCUDA {installed.Cuda} · {installed.Hashes.Count} 个文件的 SHA-256 与安装记录一致。";
    }

    /// <summary>Folder that keeps downloaded packages when auto-delete is turned off.</summary>
    public string PackageFolder => Path.Combine(Root, "llama-packages");

    void KeepOrDelete(string[] zips, string tag)
    {
        if (AppSettings.Current.DeletePackages)
        {
            foreach (var zip in zips) File.Delete(zip);
            return;
        }
        var folder = Path.Combine(PackageFolder, tag);
        Directory.CreateDirectory(folder);
        foreach (var zip in zips)
        {
            var target = Path.Combine(folder, Path.GetFileName(zip));
            try { File.Move(zip, target, true); }
            catch (IOException) { File.Copy(zip, target, true); File.Delete(zip); } // different volume
        }
    }

    public async Task Install(ReleaseChoice release, Package package, Action<double, string> progress, Action<Transfer> transfer,
        Func<string[], Task<bool>> approveMissingOptions, CancellationToken token, bool downloadRuntime = true)
    {
        using var held = Lock();
        RecoverLocked();
        var work = Path.Combine(storage, "work-" + Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(work, "bin");
        Directory.CreateDirectory(staged);
        try
        {
            var reused = downloadRuntime ? null : await Task.Run(() => MatchingRuntime(package, token), token);
            if (!downloadRuntime && reused is null)
                throw new IOException("本地 CUDA DLL 已变化。请重新检测或勾选下载 CUDA 运行库。");
            await Task.Run(() => FetchPair(release, package, work, transfer, token, downloadRuntime), token);
            progress(-1, "正在解压并验证新构建…");
            RuntimeFingerprint? runtime = reused;
            var hashes = await Task.Run(() =>
            {
                Extract(Path.Combine(work, package.Program.Name), staged, token);
                if (reused is null)
                {
                    var runtimeNames = Extract(Path.Combine(work, package.Runtime.Name), staged, token);
                    if (!runtimeNames.All(CudaRuntime.IsRuntimeFile))
                        throw new IOException("CUDA 运行库包包含无法识别的程序文件。");
                    if (CudaRuntime.RequiredFiles(package.Cuda.Major).Any(name => !runtimeNames.Contains(name, NameComparer)))
                        throw new IOException("CUDA 运行库包不完整。");
                }
                KeepOrDelete(Directory.EnumerateFiles(work, "*.zip").ToArray(), release.Build.Tag);
                if (Required.Any(name => !File.Exists(Path.Combine(staged, name)))) throw new IOException("程序包缺少 CLI、Server 或 CUDA 后端。");
                var result = new ConcurrentDictionary<string, string>(NameComparer);
                Parallel.ForEach(Directory.EnumerateFiles(staged), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                    path => result[Path.GetFileName(path)] = Hash(path));
                if (reused is not null)
                {
                    foreach (var (name, expected) in reused.Files) result[name] = expected;
                }
                else if (package.Runtime.Digest is { } digest)
                {
                    var names = CudaRuntime.RequiredFiles(package.Cuda.Major)
                        .Concat(result.Keys.Where(CudaRuntime.IsRuntimeFile)).Distinct(NameComparer);
                    runtime = new RuntimeFingerprint(digest, names.ToDictionary(name => name, name => result[name], NameComparer));
                }
                return new Dictionary<string, string>(result, NameComparer);
            }, token);
            if (reused is null && CudaRuntime.RequiredFiles(package.Cuda.Major).Any(name => !File.Exists(Path.Combine(staged, name))))
                throw new IOException("CUDA 运行库包不完整。");
            var expected = release.Build.Tag;
            // The staged build must find its CUDA runtime to report a version, so link the reused DLLs in temporarily.
            if (reused is not null)
                foreach (var name in reused.Files.Keys) LinkOrCopy(Target(name), Path.Combine(staged, name));
            var checks = await Task.WhenAll(Required.Take(2).Select(program => ReadBuild(staged, program)));
            if (reused is not null)
                foreach (var name in reused.Files.Keys) File.Delete(Path.Combine(staged, name));
            foreach (var build in checks)
                if (build.Tag != expected) throw new IOException($"所选构建为 {expected}。程序报告了以下版本。\n{build.Output}");
            var missing = await MissingScriptOptions(staged);
            if (missing.Length > 0 && !await approveMissingOptions(missing)) return;
            token.ThrowIfCancellationRequested();
            progress(-1, "正在替换程序文件…");
            await Task.Run(async () =>
            {
                var installed = new Installed(expected, package.Cuda.ToString(), hashes, runtime);
                var old = Read<State>(statePath)?.Installed;
                var names = hashes.Keys.Union(old?.Hashes.Keys.AsEnumerable() ?? [], NameComparer)
                    .Except(reused?.Files.Keys.AsEnumerable() ?? [], NameComparer).ToArray();
                await Swap(names, installed, name => hashes.ContainsKey(name) ? Path.Combine(staged, name) : null);
            });
            progress(1, $"已安装 {expected} · CUDA {package.Cuda}");
        }
        finally { Clean(work); }
    }

    /// <summary>
    /// Replaces program files by renaming within one volume: the old file is parked in a transaction folder, the new one
    /// moved into place. Nothing is copied, so a 500 MB DLL swaps instantly. Any failure moves the parked files back.
    /// </summary>
    async Task Swap(string[] names, Installed installed, Func<string, string?> nextFile)
    {
        var id = Guid.NewGuid();
        var folder = Transaction(id);
        var plan = names.Select(name => (Name: name, Target: Target(name), Source: nextFile(name))).ToArray();
        foreach (var name in installed.Hashes.Keys.Except(names, NameComparer))
        {
            var path = Target(name);
            if (!File.Exists(path) || !installed.Hashes[name].Equals(CachedHash(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"保留的文件已变化，无法完成验证。\n{name}");
        }
        var parked = new List<string>();
        foreach (var file in plan)
        {
            if (Directory.Exists(file.Target)) throw new IOException($"目录与程序文件同名。\n{file.Name}");
            if (File.Exists(file.Target))
            {
                if (!IsPortableExecutable(file.Target)) throw new IOException($"已有同名文件并非 Windows 程序，已保留。\n{file.Name}");
                try { using var check = File.Open(file.Target, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { throw new IOException($"{file.Name} 正在使用中。请先关闭 llama-server / llama-cli 再安装。"); }
                parked.Add(file.Name);
            }
            if (file.Source is not null && (!File.Exists(file.Source) || IsLink(file.Source)))
                throw new IOException($"缺少可用的程序文件。\n{file.Name}");
        }
        Directory.CreateDirectory(folder);
        var journal = new Journal(id, names, parked.ToArray());
        Write(Path.Combine(folder, "journal.json"), journal);
        try
        {
            foreach (var file in plan)
            {
                if (File.Exists(file.Target)) File.Move(file.Target, Path.Combine(folder, file.Name));
                if (file.Source is not null) File.Move(file.Source, file.Target);
            }
            var checks = await Task.WhenAll(Required.Take(2).Select(program => ReadBuild(root, program)));
            if (checks.Any(build => build.Tag != installed.Tag))
                throw new IOException($"替换后的程序构建号与 {installed.Tag} 不一致。");
            Write(statePath, new State(installed));
            File.WriteAllText(Path.Combine(folder, "committed"), "");
        }
        catch (Exception failure)
        {
            try { Undo(journal, folder); Clean(folder); }
            catch (Exception recovery)
            {
                throw new IOException($"替换中断，原文件保留在 .llama-updater\\txn-*。关闭 llama.cpp 后重新打开更新器即可自动恢复。\n{failure.Message}\n{recovery.Message}", failure);
            }
            throw new IOException($"替换失败，已恢复操作前的文件。\n{failure.Message}", failure);
        }
        Clean(folder);
        foreach (var name in names) hashCache.TryRemove(name, out _);
        foreach (var (name, hash) in installed.Hashes)
        {
            var info = new FileInfo(Target(name));
            if (info.Exists) hashCache[name] = new(info.Length, info.LastWriteTimeUtc.Ticks, hash);
        }
        SaveHashCache();
    }

    void Undo(Journal journal, string folder)
    {
        var parked = journal.Parked.ToHashSet(NameComparer);
        foreach (var name in journal.Names)
        {
            var target = Target(name);
            var saved = Path.Combine(folder, name);
            if (parked.Contains(name))
            {
                if (File.Exists(saved)) File.Move(saved, target, true);
            }
            else if (File.Exists(target)) File.Delete(target);
        }
        // state.json is written only after every file is in place, so an undone swap never points at the new build.
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    static void LinkOrCopy(string source, string destination)
    {
        if (!CreateHardLink(destination, source, IntPtr.Zero)) File.Copy(source, destination);
    }

    string Target(string name)
    {
        if (!ManagedName.IsMatch(name) || Path.GetFileName(name) != name) throw new IOException("文件清单包含无效路径。");
        var path = Path.Combine(root, name);
        if ((File.Exists(path) || Directory.Exists(path)) && IsLink(path))
            throw new IOException($"程序路径是链接，已保留。\n{name}");
        return path;
    }

    string CachedHash(string path)
    {
        var info = new FileInfo(path);
        var name = info.Name;
        if (hashCache.TryGetValue(name, out var entry) && entry.Size == info.Length && entry.Ticks == info.LastWriteTimeUtc.Ticks)
            return entry.Hash;
        var hash = Hash(path);
        hashCache[name] = new(info.Length, info.LastWriteTimeUtc.Ticks, hash);
        return hash;
    }

    void SaveHashCache()
    {
        try
        {
            Directory.CreateDirectory(storage);
            Write(hashCachePath, new Dictionary<string, HashEntry>(hashCache, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static T? Read<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;

    static void Write<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    static string Hash(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    static bool IsPortableExecutable(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D) return false;
        stream.Position = 60;
        var offset = reader.ReadInt32();
        if (offset < 64 || offset > stream.Length - 6) return false;
        stream.Position = offset;
        return reader.ReadUInt32() == 0x00004550 && reader.ReadUInt16() == 0x8664;
    }

    static List<string> Extract(string zip, string staged, CancellationToken token)
    {
        var names = new List<string>();
        using var archive = ZipFile.OpenRead(zip);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!ManagedName.IsMatch(entry.Name)) continue;
            var segments = entry.FullName.Replace('\\', '/').Split('/');
            if (segments.Any(segment => segment is "" or "." or ".." || segment.Contains(':')) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new IOException($"压缩包中有不安全的程序路径。\n{entry.FullName}");
            var path = Path.Combine(staged, entry.Name);
            if (File.Exists(path)) throw new IOException($"压缩包中的程序文件重复。\n{entry.Name}");
            entry.ExtractToFile(path);
            if (!IsPortableExecutable(path)) throw new IOException($"压缩包包含无效的 Windows x64 程序。\n{entry.Name}");
            names.Add(entry.Name);
        }
        return names;
    }

    /// <summary>Downloads the program package and (optionally) the CUDA runtime at the same time.</summary>
    public static async Task FetchPair(ReleaseChoice release, Package package, string destination,
        Action<Transfer> progress, CancellationToken token, bool downloadRuntime = true)
    {
        var assets = downloadRuntime ? new[] { package.Program, package.Runtime } : [package.Program];
        var output = assets.Select(a => Path.Combine(destination, a.Name)).ToArray();
        if (output.Any(File.Exists)) throw new IOException("下载目录已有同名压缩包。请选择其他目录。");
        var download = Path.Combine(destination, ".llama-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(download);
        var completed = new List<string>();
        try
        {
            long total = assets.Sum(asset => asset.Size);
            var received = new long[assets.Length];
            var phase = downloadRuntime ? "程序包 + CUDA 运行库" : "程序包";
            var gate = new object();
            var clock = Stopwatch.StartNew();
            long lastReport = -1000;
            void Report(bool force)
            {
                lock (gate)
                {
                    if (!force && clock.ElapsedMilliseconds - lastReport < 100) return;
                    lastReport = clock.ElapsedMilliseconds;
                }
                progress(new Transfer(received.Sum(), total, phase));
            }
            await Task.WhenAll(assets.Select((asset, i) => Releases.Download(release.Build, asset,
                Path.Combine(download, asset.Name), bytes => { Volatile.Write(ref received[i], bytes); Report(false); }, token)));
            Report(true);
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < assets.Length; i++)
            {
                File.Move(Path.Combine(download, assets[i].Name), output[i]);
                completed.Add(output[i]);
            }
        }
        catch
        {
            foreach (var path in completed) File.Delete(path);
            throw;
        }
        finally { Clean(download); }
    }

    static void Clean(string path)
    {
        try { if (Directory.Exists(path) && !IsLink(path)) Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
