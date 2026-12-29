using System;
using System.IO;
using AdvancedSettings.Core;
using Xunit;

namespace AdvancedSettings.Tests;

public sealed class RefreshProfileStoreTests
{
    [Theory]
    [InlineData(0.0, 30.0, true)]
    [InlineData(60.0, 30.0, true)]
    [InlineData(30.0, 30.0, true)]
    [InlineData(15.0, 30.0, false)]
    [InlineData(1.875, 30.0, false)]
    [InlineData(1.875, 0.0, true)]
    public void ShouldPersist_EnforcesPrankRateThreshold(double targetHz, double minPersistedHz, bool expected)
    {
        Assert.Equal(expected, RefreshProfileStore.ShouldPersist(targetHz, minPersistedHz));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsProfilesAndIgnoresGuestZero()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "adv-nrr-tests-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(tempDir, "note_refresh_rate.txt");
        try
        {
            var store = new RefreshProfileStore();
            store.Set(0UL, 60.0);
            store.Set(100001UL, 60.0);
            store.Set(100002UL, 30.0);
            store.Set(100003UL, 60.0);
            store.Set(100003UL, 0.0);

            Assert.Equal(2, store.Count);
            store.SaveFile(file);

            var reloaded = new RefreshProfileStore();
            reloaded.LoadFile(file);

            Assert.Equal(2, reloaded.Count);
            Assert.Equal(0.0, reloaded.GetOrNative(0UL), 6);
            Assert.Equal(60.0, reloaded.GetOrNative(100001UL), 6);
            Assert.Equal(30.0, reloaded.GetOrNative(100002UL), 6);
            Assert.Equal(0.0, reloaded.GetOrNative(100003UL), 6);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
