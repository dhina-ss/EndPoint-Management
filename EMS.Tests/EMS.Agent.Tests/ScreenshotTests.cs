using System.Drawing;
using System.Runtime.Versioning;
using EMS.Agent.Helpers;
using EMS.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EMS.Agent.Tests;

[SupportedOSPlatform("windows")]
public class ScreenshotTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), $"ems-ss-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void EncodeJpeg_DownscalesWideBitmapAndProducesValidJpeg()
    {
        using var bmp = new Bitmap(2560, 1440);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.SteelBlue);
        }

        var shot = ScreenshotHelper.EncodeJpeg(bmp, quality: 60, maxWidth: 1920);

        Assert.Equal(1920, shot.Width);
        Assert.Equal(1080, shot.Height);
        Assert.True(shot.FileSize > 0);
        var rawBytes = Convert.FromBase64String(shot.ImageB64);
        Assert.Equal(shot.FileSize, rawBytes.Length);
        // JPEG magic bytes FF D8
        Assert.Equal(0xFF, rawBytes[0]);
        Assert.Equal(0xD8, rawBytes[1]);
    }

    [Fact]
    public void EncodeJpeg_PreservesSmallerBitmapDimensions()
    {
        using var bmp = new Bitmap(1280, 720);

        var shot = ScreenshotHelper.EncodeJpeg(bmp, quality: 60, maxWidth: 1920);

        Assert.Equal(1280, shot.Width);
        Assert.Equal(720, shot.Height);
    }

    [Fact]
    public void LoginPolicyStore_PersistsScreenshotInterval()
    {
        var path = Path.Combine(_tempDir, "login-policy.json");
        var store = new LoginPolicyStore(NullLogger<LoginPolicyStore>.Instance, path);

        Assert.Null(store.ScreenshotIntervalMinutes());
        Assert.Null(store.UpdatedAtUtc());

        store.Set(requireLoginEachStartup: true, inactivityLockSeconds: 300, inactivityAlertSeconds: 600, screenshotIntervalMinutes: 15);

        Assert.True(store.RequireLoginEachStartup());
        Assert.Equal(300, store.InactivityLockSeconds());
        Assert.Equal(600, store.InactivityAlertSeconds());
        Assert.Equal(15, store.ScreenshotIntervalMinutes());
        Assert.NotNull(store.UpdatedAtUtc());

        store.Set(requireLoginEachStartup: true, inactivityLockSeconds: 300, inactivityAlertSeconds: 600, screenshotIntervalMinutes: null);
        Assert.Null(store.ScreenshotIntervalMinutes());
    }
}
