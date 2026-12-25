using System;
using System.IO;
using NoteRefreshRate.Core;
using Xunit;

namespace NoteRefreshRate.Tests;

public sealed class RefreshProfileStoreTests
{
    [Theory]
    [InlineData(0.0, 30.0, true)]     // Native always persists
    [InlineData(60.0, 30.0, true)]    // Normal cab rate persists
    [InlineData(30.0, 30.0, true)]    // Threshold inclusive
    [InlineData(15.0, 30.0, false)]   // Prank rate is session-only
    [InlineData(1.875, 30.0, false)]  // Ultra-low prank rate is session-only
    [InlineData(1.875, 0.0, true)]    // Threshold 0 disables session-only filter
    public void ShouldPersist_EnforcesPrankRateThreshold(double targetHz, double minPersistedHz, bool expected)
    {
        Assert.Equal(expected, RefreshProfileStore.ShouldPersist(targetHz, minPersistedHz));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsProfilesAndIgnoresGuestZero()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nrr-tests-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(tempDir, "profiles.txt");
        try
        {
            var store = new RefreshProfileStore();
            store.Set(0UL, 60.0);          // Guest ID 0 must be ignored
            store.Set(100001UL, 60.0);
            store.Set(100002UL, 30.0);
            store.Set(100003UL, 60.0);
            store.Set(100003UL, 0.0);      // Setting back to Native removes entry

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
