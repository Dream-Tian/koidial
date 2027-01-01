using KoiDial.Live;
using KoiDial.Settings;
using KoiDial.Platform;

namespace KoiDial.Core.Tests;

public sealed class SettingsDurabilityTests
{
    private static CrossSettingsStore Store(LiveTestHome home) =>
        new(home.Root, new LiveSourceDetector(home.Root, "", [], _ => null));

    [Fact]
    public void Failed_write_returns_failure_without_leaving_temporary_file()
    {
        using var home = new LiveTestHome();
        var store = Store(home);
        Directory.CreateDirectory(Path.Combine(home.Root, "app-settings.json"));
        Assert.False(store.Save(new CrossAppSettings(DeviceName: "not saved")));
        Assert.NotNull(store.LastSaveError);
        Assert.Empty(Directory.GetFiles(home.Root, "*.tmp-*"));
    }

    [Fact]
    public void Corrupt_primary_recovers_previous_valid_backup_and_does_not_overwrite_it()
    {
        using var home = new LiveTestHome();
        var store = Store(home);
        Assert.True(store.Save(new CrossAppSettings(DeviceName: "first")));
        Assert.True(store.Save(new CrossAppSettings(DeviceName: "second")));
        File.WriteAllText(Path.Combine(home.Root, "app-settings.json"), "{broken");
        var recovered = store.Load();
        Assert.Equal("first", recovered.DeviceName);
        Assert.NotNull(store.LastLoadWarning);
        Assert.True(store.Save(recovered with { DeviceName = "third" }));
        Assert.Equal("third", store.Load().DeviceName);
        Assert.Null(store.LastLoadWarning);
        File.WriteAllText(Path.Combine(home.Root, "app-settings.json"), "{broken again");
        Assert.Equal("first", store.Load().DeviceName);
    }

    [Fact]
    public void Pending_credentials_are_recoverable_metadata_only()
    {
        using var home = new LiveTestHome();
        var store = Store(home);
        var account = CodingPlanAccount.Create("glm-cn", "fixture");
        Assert.True(store.Save(new CrossAppSettings(PendingCodingPlanCleanup: [account.Id, "invalid"])));
        Assert.Equal(account.Id, Assert.Single(store.Load().PendingCodingPlanCleanup!));
        Assert.Empty(store.Load().EffectiveCodingPlanAccounts);
    }
}
