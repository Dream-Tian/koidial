using KoiDial.Updates;

namespace KoiDial.Core.Tests;

public class UpdateManifestTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Example = """
        {
          "version": "1.6.0",
          "notes": "修复了一些问题\n第二行说明",
          "platforms": {
            "macos-arm64": {
              "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-1.6.0-macos-arm64.zip",
              "sha256": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
              "size": 42
            },
            "windows-x64": {
              "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-Setup-1.6.0.exe",
              "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "size": 84
            }
          }
        }
        """;

    [Fact]
    public void Parses_the_current_platform_asset_notes_and_normalized_hash()
    {
        var manifest = UpdateManifestParser.Parse(Example, UpdateManifestParser.MacOsArm64);

        Assert.NotNull(manifest);
        Assert.Equal("1.6.0", manifest!.VersionText);
        Assert.Equal(new Version(1, 6, 0), manifest.Version);
        Assert.Equal("修复了一些问题\n第二行说明", manifest.Notes);
        Assert.EndsWith("/KoiDial-1.6.0-macos-arm64.zip", manifest.Asset.Url);
        Assert.Equal(Sha, manifest.Asset.Sha256);
        Assert.Equal(42, manifest.Asset.SizeBytes);

        var windows = UpdateManifestParser.Parse(Example, UpdateManifestParser.WindowsX64);
        Assert.NotNull(windows);
        Assert.EndsWith("/KoiDial-Setup-1.6.0.exe", windows!.Asset.Url);
        Assert.Equal(84, windows.Asset.SizeBytes);
    }

    [Fact]
    public void Rejects_missing_platform_and_malformed_or_insecure_assets()
    {
        Assert.Null(UpdateManifestParser.Parse(Example, "linux-x64"));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("https://", "file://"), UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace(Sha.ToUpperInvariant(), "not-a-hash"), UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse("not json", UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("\"size\": 42", "\"size\": -1"), UpdateManifestParser.MacOsArm64));
    }

    [Fact]
    public void Accepts_a_v_prefixed_version_and_missing_optional_fields()
    {
        var json = $$"""
            {
              "version": "v1.6.0",
              "platforms": {
                "windows-x64": {
                  "url": "https://example.com/KoiDial.exe",
                  "sha256": "{{Sha}}"
                }
              }
            }
            """;

        var manifest = UpdateManifestParser.Parse(json, UpdateManifestParser.WindowsX64);

        Assert.NotNull(manifest);
        Assert.Equal("1.6.0", manifest!.VersionText);
        Assert.Equal(string.Empty, manifest.Notes);
        Assert.Equal(0, manifest.Asset.SizeBytes);
    }
    [Theory]
    [InlineData("http://example.com/a", false)]
    [InlineData("https://user@example.com/a", false)]
    [InlineData("http://127.0.0.1:8080/a", true)]
    [InlineData("http://[::1]:8080/a", true)]
    [InlineData("https://example.com/a", true)]
    public void Validates_network_origin(string url, bool allowed) =>
        Assert.Equal(allowed, UpdateManifestParser.TryGetAllowedUri(url, out _));

    [Fact]
    public void Rejects_oversized_packages_and_remote_plain_http()
    {
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("https://","http://"), UpdateManifestParser.MacOsArm64));
        Assert.Null(UpdateManifestParser.Parse(Example.Replace("\"size\": 42", "\"size\": 1073741825"), UpdateManifestParser.MacOsArm64));
        Assert.False(UpdateService.IsAllowedRedirect(new Uri("https://example.com/a"), new Uri("http://127.0.0.1/a")));
        Assert.True(UpdateService.IsAllowedRedirect(new Uri("https://example.com/a"), new Uri("https://cdn.example.com/a")));
    }

    [Fact]
    public async Task Bounded_reader_rejects_oversize_and_install_rechecks_hash()
    {
        using var content = new ByteArrayContent(new byte[10]);
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.ReadBoundedAsync(content, 9, CancellationToken.None));
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "fixture");
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            var asset = new UpdateAsset("https://example.com/test.zip", sha, 7);
            UpdateService.VerifyPackage(path, asset);
            File.WriteAllText(path, "changed");
            Assert.Throws<InvalidDataException>(() => UpdateService.VerifyPackage(path, asset));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rollback_script_keeps_backup_until_launch_survives_and_restores_on_failure()
    {
        var script = UpdateService.BuildMacInstallScript("/a/KoiDial.app","/a/stage/KoiDial.app","/a/stage",123);
        Assert.Contains("previous.app", script);
        Assert.Contains("kill -0", script);
        Assert.Contains("failed.app", script);
        Assert.Contains("/bin/mv \"$backup\" \"$app\"", script);
        Assert.True(script.IndexOf("while [ \"$i\" -lt 10 ]", StringComparison.Ordinal) < script.IndexOf("/bin/rm -rf", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("KoiDial.app/Contents/Info.plist", true)]
    [InlineData("../elsewhere", false)]
    [InlineData("/absolute/path", false)]
    public void Archive_rejects_paths_that_can_escape_staging(string entry, bool allowed)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var stream = File.Create(path))
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry(entry).Open())) writer.Write("fixture");
            if (allowed) UpdateService.ValidateArchive(path);
            else Assert.Throws<InvalidDataException>(() => UpdateService.ValidateArchive(path));
        }
        finally { File.Delete(path); }
    }

}
