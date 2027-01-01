using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using KoiDial.Platform;
using KoiDial.Updates;

namespace KoiDial;

internal sealed record UpdateCheckResult(
    UpdateManifest Manifest,
    bool IsNewer,
    Version CurrentVersion);

internal sealed record UpdateDownloadProgress(long Received, long Total, double? Percent);

/// <summary>
/// 应用内更新：读取清单、下载并校验 SHA-256，然后交给当前平台完成替换和重启。
/// 未签名的构建只依赖 GitHub HTTPS 清单里的哈希，不会修改系统安全设置。
/// </summary>
internal static class UpdateService
{
    private const string LsRegister =
        "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister";

    /// <summary>由 App 启动时设置：返回设置页里的本地代理地址；为空时跟随系统代理。</summary>
    public static Func<string?> ProxyAddressProvider { get; set; } = static () => null;

    private static readonly object HttpGate = new();
    private static HttpClient? _http;
    private static string _httpProxyKey = "\0";

    /// <summary>
    /// 设置页改了本地代理后，下一次请求自动换用新代理；留空时仍跟随系统代理。
    /// </summary>
    private static HttpClient Http
    {
        get
        {
            var key = ProxyAddressProvider() ?? string.Empty;
            lock (HttpGate)
            {
                if (_http is not null && string.Equals(_httpProxyKey, key, StringComparison.Ordinal))
                {
                    return _http;
                }

                _http?.Dispose();
                _http = CreateHttpClient(key);
                _httpProxyKey = key;
                return _http;
            }
        }
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    public static async Task<UpdateCheckResult> CheckAsync(
        string manifestUrl,
        CancellationToken cancellationToken = default)
    {
        if (!UpdateManifestParser.TryGetAllowedUri(manifestUrl, out var uri))
        {
            throw new InvalidOperationException("更新地址仅允许 HTTPS 或本机回环 HTTP（开发测试）。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await GetCheckedAsync(uri!, timeout.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"更新清单请求失败（HTTP {(int)response.StatusCode}）。");
        }

        var json = Encoding.UTF8.GetString(await ReadBoundedAsync(response.Content, UpdateManifestParser.MaxManifestBytes, timeout.Token).ConfigureAwait(false)).TrimStart('\uFEFF');
        var platform = UpdateManifestParser.CurrentPlatformKey();
        var manifest = UpdateManifestParser.Parse(json, platform)
            ?? throw new InvalidOperationException($"更新清单里没有当前平台（{platform}）的安装包。");
        if (!IsAllowedRedirect(uri!, new Uri(manifest.Asset.Url)))
            throw new InvalidDataException("更新清单提供了不安全的安装包地址。");
        var current = CurrentVersion;
        return new UpdateCheckResult(manifest, manifest.Version > current, current);
    }

    public static async Task<string> DownloadAsync(
        UpdateManifest manifest,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var asset = manifest.Asset;
        if (!UpdateManifestParser.TryGetAllowedUri(asset.Url, out var uri) ||
            asset.SizeBytes < 0 || asset.SizeBytes > UpdateManifestParser.MaxPackageBytes)
            throw new InvalidDataException("更新包地址或大小不安全。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        cancellationToken = deadline.Token;
        var directory = Path.Combine(Path.GetTempPath(), "KoiDialUpdates");
        Directory.CreateDirectory(directory);
        var extension = Path.GetExtension(uri!.AbsolutePath).ToLowerInvariant();
        if (extension is not (".zip" or ".exe")) extension = ".bin";
        var path = Path.Combine(directory, $"KoiDial-{manifest.Version}-{Guid.NewGuid():N}{extension}");

        try
        {
            using var response = await GetCheckedAsync(uri!, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"更新包下载失败（HTTP {(int)response.StatusCode}）。");
            }

            if (response.Content.Headers.ContentLength > UpdateManifestParser.MaxPackageBytes ||
                (asset.SizeBytes > 0 && response.Content.Headers.ContentLength is { } length && length != asset.SizeBytes))
                throw new InvalidDataException("更新包大小不符或超过 1 GiB。");
            var total = asset.SizeBytes > 0 ? asset.SizeBytes : response.Content.Headers.ContentLength ?? 0;
            progress?.Report(new UpdateDownloadProgress(0, total, total > 0 ? 0 : null));
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 81920, useAsync: true);

            var buffer = new byte[81920];
            long received = 0;
            var clock = Stopwatch.StartNew();
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (received + read > UpdateManifestParser.MaxPackageBytes ||
                    (asset.SizeBytes > 0 && received + read > asset.SizeBytes))
                    throw new InvalidDataException("更新包大小超过允许限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (clock.ElapsedMilliseconds < 120 && received < total) continue;
                clock.Restart();
                progress?.Report(new UpdateDownloadProgress(
                    received,
                    total,
                    total > 0 ? Math.Min(100, received * 100d / total) : null));
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (asset.SizeBytes > 0 && received != asset.SizeBytes)
            {
                throw new InvalidDataException($"下载文件大小不符（清单 {asset.SizeBytes} 字节，实际 {received} 字节）。");
            }

            // 用独占的下载流回读磁盘内容。另开一个读句柄会与 FileShare.None 冲突。
            output.Position = 0;
            var hash = await SHA256.HashDataAsync(output, cancellationToken).ConfigureAwait(false);
            var actualSha = Convert.ToHexString(hash);
            if (!string.Equals(actualSha, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("下载文件的 SHA-256 校验失败。");
            }

            progress?.Report(new UpdateDownloadProgress(received, total, 100));
            return path;
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    /// <summary>
    /// 启动平台安装器。调用方在成功后应立即退出应用；Windows 安装器会重新启动新版，
    /// macOS 会等当前进程退出后替换 .app 并重新打开。
    /// </summary>
    public static bool StartInstall(string packagePath, UpdateManifest manifest, out string error)
    {
        try
        {
            VerifyPackage(packagePath, manifest.Asset);
            if (OperatingSystem.IsWindows())
            {
                VerifyWindowsPublisher(packagePath);
                StartWindowsInstaller(packagePath);
                error = string.Empty;
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                StartMacInstaller(packagePath, manifest);
                error = string.Empty;
                return true;
            }

            error = "当前平台不支持应用内自动安装。";
            return false;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static void StartWindowsInstaller(string packagePath)
    {
        if (!packagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Windows 更新包不是安装器。");
        }

        var start = new ProcessStartInfo(packagePath)
        {
            UseShellExecute = true,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Path.GetTempPath()
        };
        if (Process.Start(start) is null)
        {
            throw new InvalidOperationException("无法启动 Windows 安装器。");
        }
    }

    private static void StartMacInstaller(string packagePath, UpdateManifest manifest)
    {
        if (!packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("macOS 更新包不是 zip 压缩包。");
        }

        var app = FindCurrentAppBundle()
            ?? throw new InvalidOperationException("当前不是从 KoiDial.app 启动，无法自动替换应用；请下载 DMG 手动安装。");
        var parent = Path.GetDirectoryName(app)
            ?? throw new InvalidOperationException("找不到应用所在目录。");
        var staging = Path.Combine(parent, ".KoiDial-update-" + Guid.NewGuid().ToString("N"));
        var script = Path.Combine(Path.GetTempPath(), "koidial-update-" + Guid.NewGuid().ToString("N") + ".sh");
        try
        {
            ValidateArchive(packagePath);
            Directory.CreateDirectory(staging);
            RunCaptured("/usr/bin/ditto", new[] { "-x", "-k", packagePath, staging },
                "解压 macOS 更新包失败");
            var newApp = Directory.EnumerateDirectories(staging, "*.app", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(candidate => File.Exists(Path.Combine(candidate, "Contents", "MacOS", "KoiDial")))
                ?? throw new InvalidDataException("更新包里没有 KoiDial.app。");
            ValidateMacBundle(newApp, manifest.VersionText, app);

            File.WriteAllText(script, BuildMacInstallScript(app, newApp, staging, Environment.ProcessId),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(script);
            if (Process.Start(start) is null)
            {
                throw new InvalidOperationException("无法启动 macOS 更新脚本。");
            }
        }
        catch
        {
            TryDeleteDirectory(staging);
            TryDeleteFile(script);
            throw;
        }
    }

    private static string? FindCurrentAppBundle()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(executable));
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (directory.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(directory, "Contents", "Info.plist")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    internal static void VerifyPackage(string path, UpdateAsset asset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > UpdateManifestParser.MaxPackageBytes || stream.Length <= 0 ||
            (asset.SizeBytes > 0 && stream.Length != asset.SizeBytes))
            throw new InvalidDataException("安装前更新包大小校验失败。");
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装前 SHA-256 校验失败。");
    }

    internal static void ValidateArchive(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (zip.Entries.Count > 20000) throw new InvalidDataException("更新压缩包文件过多。");
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.TrimEnd('/');
            if (name.Length == 0 || name.StartsWith('/') || name.Contains('\\') ||
                name.Split('/').Any(x => x is "" or "." or ".." || x.Contains(':')) ||
                !names.Add(name.Normalize()))
                throw new InvalidDataException("更新包含不安全或重复路径。");
            if (entry.Length > 4L * 1024 * 1024 * 1024 - total)
                throw new InvalidDataException("更新包解压大小超过 4 GiB。");
            total += entry.Length;
            var type = (entry.ExternalAttributes >> 16) & 0xF000;
            if (type == 0xA000)
            {
                if (!name.EndsWith(".app/Contents/MacOS/Buoy", StringComparison.Ordinal) || entry.Length > 64)
                    throw new InvalidDataException("更新包含不安全的符号链接。");
                using var reader = new StreamReader(entry.Open());
                if (reader.ReadToEnd() != "KoiDial") throw new InvalidDataException("更新包含不安全的符号链接。");
            }
            else if (type is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException("更新包含不支持的文件类型。");
        }
        if (names.Any(name => name.Contains(".app/Contents/MacOS/Buoy/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("更新包含符号链接下的子路径。");
    }

    private static void ValidateMacBundle(string app, string expectedVersion, string installedApp)
    {
        var info = Path.Combine(app, "Contents", "Info.plist");
        string ReadKey(string key) => RunCaptured("/usr/libexec/PlistBuddy", ["-c", $"Print :{key}", info], "读取更新包信息失败").Trim();
        if (ReadKey("CFBundleIdentifier") != "app.buoy.desktop" ||
            ReadKey("CFBundleExecutable") != "KoiDial" ||
            ReadKey("CFBundleShortVersionString") != expectedVersion)
            throw new InvalidDataException("更新包身份、可执行文件或版本号不符。");
        RunCaptured("/usr/bin/codesign", ["--verify", "--deep", "--strict", app], "macOS 更新包签名校验失败");
        string? Team(string path)
        {
            var metadata = RunCaptured("/usr/bin/codesign", ["-dv", "--verbose=4", path], "读取 macOS 签名失败", stderrOutput: true);
            var team = metadata.Split('\n').FirstOrDefault(line => line.StartsWith("TeamIdentifier=", StringComparison.Ordinal))?.Split('=', 2)[1].Trim();
            return team is null or "not set" ? null : team;
        }
        var trustedTeam = Team(installedApp);
        if (trustedTeam is not null)
        {
            if (Team(app) != trustedTeam || trustedTeam.Any(c => !char.IsAsciiLetterOrDigit(c)))
                throw new InvalidDataException("更新包签名团队与当前安装不一致。");
            RunCaptured("/usr/bin/codesign",
                ["--verify", "--strict", "-R=anchor apple generic and certificate leaf[subject.OU] = \"" + trustedTeam + "\"", app],
                "更新包未通过 Apple 签名身份检查");
        }
    }

    private static void VerifyWindowsPublisher(string path)
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        (string Status, string Thumbprint) Signature(string file)
        {
            var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["KOIDIAL_VERIFY_FILE"] = file;
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                "$s=Get-AuthenticodeSignature -LiteralPath $env:KOIDIAL_VERIFY_FILE; [Console]::WriteLine([string]$s.Status); [Console]::WriteLine([string]$s.SignerCertificate.Thumbprint)" })
                start.ArgumentList.Add(arg);
            using var proc = Process.Start(start) ?? throw new InvalidOperationException("无法检查 Windows 更新签名。");
            var result = proc.StandardOutput.ReadToEndAsync();
            var error = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(30000)) { proc.Kill(); throw new InvalidOperationException("Windows 签名校验超时。"); }
            if (proc.ExitCode != 0) throw new InvalidDataException("Windows 签名校验失败。");
            _ = error.GetAwaiter().GetResult();
            var parts = result.GetAwaiter().GetResult().Split('\n').Select(x => x.Trim()).ToArray();
            return (parts[0], parts.Length > 1 ? parts[1] : "");
        }
        var incoming = Signature(path);
        var current = Signature(Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。"));
        if (incoming.Status is not ("Valid" or "NotSigned") ||
            current.Status is not ("Valid" or "NotSigned") ||
            (current.Status == "Valid" && (incoming.Status != "Valid" || incoming.Thumbprint != current.Thumbprint)))
            throw new InvalidDataException("Windows 更新签名无效或与当前签名身份不一致。");
    }

    internal static string BuildMacInstallScript(string appPath, string newAppPath, string stagingPath, int processId)
    {
        var exe = Path.Combine(appPath, "Contents", "MacOS", "KoiDial");
        return string.Join('\n', new[]
        {
            "#!/bin/sh", "set -u", $"app={ShellQuote(appPath)}",
            $"new={ShellQuote(newAppPath)}", $"stage={ShellQuote(stagingPath)}",
            $"exe={ShellQuote(exe)}", "backup=\"$stage/previous.app\"",
            "refresh_registration() {",
            "  /usr/bin/pkill -f 'KoiDialWidget.appex/Contents/MacOS/KoiDialWidget' >/dev/null 2>&1 || true",
            $"  {ShellQuote(LsRegister)} -f \"$app\" >/dev/null 2>&1 || true",
            "  /usr/bin/pluginkit -a \"$app/Contents/PlugIns/KoiDialWidget.appex\" >/dev/null 2>&1 || true",
            "}",
            "new_pid() { /bin/ps -axo pid=,comm= | while read -r pid path; do [ \"$path\" = \"$exe\" ] && { echo \"$pid\"; break; }; done; }",
            "i=0",
            $"while kill -0 {processId} 2>/dev/null; do i=$((i+1)); [ \"$i\" -lt 150 ] || exit 1; sleep 0.2; done",
            "/bin/mv \"$app\" \"$backup\" || exit 1",
            "if /bin/mv \"$new\" \"$app\"; then",
            "  refresh_registration",
            "  if /usr/bin/open \"$app\"; then",
            "    i=0; pid=''",
            "    while [ \"$i\" -lt 40 ]; do pid=$(new_pid); [ -n \"$pid\" ] && break; i=$((i+1)); sleep 0.5; done",
            "    if [ -n \"$pid\" ]; then",
            "      i=0; while [ \"$i\" -lt 10 ] && kill -0 \"$pid\" 2>/dev/null && [ \"$(new_pid)\" = \"$pid\" ]; do i=$((i+1)); sleep 1; done",
            "      if [ \"$i\" -eq 10 ]; then /bin/rm -rf \"$stage\"; exit 0; fi",
            "    fi",
            "  fi",
            "  pid=$(new_pid); [ -z \"$pid\" ] || { kill \"$pid\" 2>/dev/null || true; sleep 2; }",
            "  [ -z \"$(new_pid)\" ] || exit 1",
            "  /bin/mv \"$app\" \"$stage/failed.app\" || exit 1",
            "fi",
            "/bin/mv \"$backup\" \"$app\" || exit 1",
            "refresh_registration",
            "/usr/bin/open \"$app\"",
            "exit 1"
        }) + "\n";
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string RunCaptured(string fileName, IReadOnlyList<string> arguments, string errorPrefix, bool stderrOutput = false)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"{errorPrefix}。");
        var errorTask = process.StandardError.ReadToEndAsync();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(5).TotalMilliseconds))
        { process.Kill(); throw new InvalidOperationException(errorPrefix + "：超时。"); }
        var error = errorTask.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(errorPrefix + (error.Length > 0 ? "：" + error : "。"));
        }
        return stderrOutput ? error : outputTask.GetAwaiter().GetResult();
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit) throw new InvalidDataException("更新清单过大。");
        using var outStream = new MemoryStream();
        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (outStream.Length + count > limit) throw new InvalidDataException("更新清单过大。");
            outStream.Write(buffer, 0, count);
        }
        return outStream.ToArray();
    }

    internal static bool IsAllowedRedirect(Uri original, Uri next) =>
        UpdateManifestParser.IsAllowedUrl(next) &&
        (next.Scheme == Uri.UriSchemeHttps || (original.IsLoopback && original.Scheme == Uri.UriSchemeHttp && next.Host == original.Host));

    private static async Task<HttpResponseMessage> GetCheckedAsync(Uri original, CancellationToken ct)
    {
        var next = original;
        for (var i = 0; i < 8; i++)
        {
            if (!IsAllowedRedirect(original, next)) throw new InvalidDataException("更新请求重定向到不安全地址。");
            var res = await Http.GetAsync(next, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)res.StatusCode is not (301 or 302 or 303 or 307 or 308)) return res;
            using (res)
            {
                if (res.Headers.Location is not { } location) throw new InvalidDataException("更新重定向缺少地址。");
                var target = new Uri(next, location);
                if (next.Scheme == Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("禁止 HTTPS 降级重定向。");
                next = target;
            }
        }
        throw new InvalidDataException("更新重定向次数过多。");
    }

    private static HttpClient CreateHttpClient(string proxyAddress)
    {
        var client = OutboundNetwork.CreateClient(proxyAddress, Timeout.InfiniteTimeSpan, allowAutoRedirect: false);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KoiDial");
        return client;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不覆盖原始下载错误。
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不覆盖原始更新错误。
        }
    }
}
