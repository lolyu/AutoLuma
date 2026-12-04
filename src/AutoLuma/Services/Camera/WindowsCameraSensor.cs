using System.Runtime.InteropServices;
using AutoLuma.Models;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace AutoLuma.Services.Camera;

/// <summary>
/// Captures a short warmup burst from a Windows RGB webcam via WinRT MediaCapture,
/// computes ambient luminance in RAM (never saving images to disk), and immediately releases the camera.
/// </summary>
public sealed class WindowsCameraSensor : ICameraBrightnessSensor
{
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    public async Task<IReadOnlyList<CameraDeviceInfo>> GetAvailableCamerasAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<CameraDeviceInfo>();

        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync().AsTask(cancellationToken).ConfigureAwait(false);
            foreach (var group in groups)
            {
                bool hasColorSource = group.SourceInfos.Any(info => info.SourceKind == MediaFrameSourceKind.Color);
                if (!hasColorSource)
                {
                    continue;
                }

                results.Add(new CameraDeviceInfo(
                    Id: group.Id,
                    Name: string.IsNullOrWhiteSpace(group.DisplayName) ? "RGB Camera" : group.DisplayName.Trim(),
                    IsColorCamera: true));
            }
        }
        catch
        {
        }

        if (results.Count > 0)
        {
            // Prefer physical USB/integrated cameras ahead of virtual composite camera groups.
            return results
                .OrderBy(c => c.Id.Contains("SWD#SGDEVAPI", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Fallback to DeviceInformation if MediaFrameSourceGroup returned nothing.
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            foreach (var dev in devices)
            {
                if (!dev.IsEnabled)
                {
                    continue;
                }

                string name = dev.Name ?? "Camera";
                if (IsLikelyInfraredCamera(name))
                {
                    continue;
                }

                results.Add(new CameraDeviceInfo(dev.Id, name, IsColorCamera: true));
            }
        }
        catch
        {
        }

        return results;
    }

    public async Task<AmbientLightSample> CaptureSampleAsync(
        CameraSettings settings,
        double? currentScreenBrightness01 = null,
        bool respectPrivacyGuard = true,
        CancellationToken cancellationToken = default)
    {
        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (respectPrivacyGuard
                && settings.SkipWhenCameraOrMicInUse
                && MediaActivityDetector.IsCameraOrMicInUseByAnotherApp(out string? activeApp))
            {
                return new AmbientLightSample(
                    CapturedAt: DateTimeOffset.Now,
                    CameraId: string.Empty,
                    CameraName: "Paused",
                    MeanLuma: 0,
                    TrimmedLuma: 0,
                    ExposureEv: null,
                    AmbientLevel01: 0,
                    SuggestedBrightness: 50,
                    AmbientLabel: "Paused",
                    Success: false,
                    ErrorMessage: $"Camera paused while {activeApp} is using webcam/mic.",
                    SkippedDueToPrivacy: true);
            }

            var cameras = await GetAvailableCamerasAsync(cancellationToken).ConfigureAwait(false);
            if (cameras.Count == 0)
            {
                return FailedSample("", "No Camera", "No RGB camera detected on this device.");
            }

            CameraDeviceInfo? selected = null;
            if (!string.IsNullOrWhiteSpace(settings.SelectedCameraId))
            {
                selected = cameras.FirstOrDefault(c =>
                    string.Equals(c.Id, settings.SelectedCameraId, StringComparison.OrdinalIgnoreCase));
            }

            selected ??= cameras[0];

            return await CaptureFromCameraAsync(selected, settings, currentScreenBrightness01, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return FailedSample("", "Camera Blocked",
                "Camera access denied. Enable camera permission for desktop apps in Windows Settings → Privacy & security → Camera.");
        }
        catch (Exception ex)
        {
            return FailedSample("", "Camera Error", FriendlyCameraError(ex));
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private static async Task<AmbientLightSample> CaptureFromCameraAsync(
        CameraDeviceInfo camera,
        CameraSettings settings,
        double? currentScreenBrightness01,
        CancellationToken cancellationToken)
    {
        MediaFrameSourceGroup? targetGroup = null;
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync().AsTask(cancellationToken).ConfigureAwait(false);
            targetGroup = groups.FirstOrDefault(g => string.Equals(g.Id, camera.Id, StringComparison.OrdinalIgnoreCase))
                ?? groups.FirstOrDefault(g => g.SourceInfos.Any(s => s.SourceKind == MediaFrameSourceKind.Color));
        }
        catch
        {
        }

        using var mediaCapture = new MediaCapture();
        var initSettings = new MediaCaptureInitializationSettings
        {
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl
        };

        if (targetGroup is not null)
        {
            initSettings.SourceGroup = targetGroup;
        }
        else
        {
            initSettings.VideoDeviceId = camera.Id;
        }

        try
        {
            await mediaCapture.InitializeAsync(initSettings).AsTask(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Camera may be in use by a video call (Teams/Zoom). Try SharedReadOnly cleanly or skip.
            initSettings.SharingMode = MediaCaptureSharingMode.SharedReadOnly;
            try
            {
                await mediaCapture.InitializeAsync(initSettings).AsTask(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return FailedSample(camera.Id, camera.Name, "Camera is currently in use by another application (skipped).");
            }
        }

        var colorSource = mediaCapture.FrameSources.Values
            .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            ?? mediaCapture.FrameSources.Values.FirstOrDefault();

        if (colorSource is null)
        {
            return FailedSample(camera.Id, camera.Name, "Selected camera has no readable color video stream.");
        }

        // Select a lightweight resolution (prefer smallest width >= 160) so sampling is fast and low-power.
        if (initSettings.SharingMode == MediaCaptureSharingMode.ExclusiveControl)
        {
            try
            {
                var preferredFormat = colorSource.SupportedFormats
                    .Where(f => f.VideoFormat is not null && f.VideoFormat.Width >= 160)
                    .OrderBy(f => f.VideoFormat.Width * f.VideoFormat.Height)
                    .FirstOrDefault();

                if (preferredFormat is not null)
                {
                    await colorSource.SetFormatAsync(preferredFormat).AsTask(cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                // Keep camera default format if format change is unsupported.
            }
        }

        byte[]? capturedBytes = null;
        int capturedWidth = 0;
        int capturedHeight = 0;
        int frameCount = 0;
        const int targetWarmupFrames = 5;

        var frameReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameLock = new object();

        using var reader = await mediaCapture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        reader.FrameArrived += (sender, _) =>
        {
            using var frame = sender.TryAcquireLatestFrame();
            var rawBitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (rawBitmap is null)
            {
                return;
            }

            SoftwareBitmap? bgraBitmap = null;
            try
            {
                bgraBitmap = rawBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                    ? rawBitmap
                    : SoftwareBitmap.Convert(rawBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);

                int width = bgraBitmap.PixelWidth;
                int height = bgraBitmap.PixelHeight;
                uint byteLength = (uint)(width * height * 4);
                var ibuffer = new Windows.Storage.Streams.Buffer(byteLength);
                bgraBitmap.CopyToBuffer(ibuffer);

                using var dataReader = DataReader.FromBuffer(ibuffer);
                byte[] pixels = new byte[ibuffer.Length];
                dataReader.ReadBytes(pixels);

                lock (frameLock)
                {
                    frameCount++;
                    capturedBytes = pixels;
                    capturedWidth = width;
                    capturedHeight = height;

                    if (frameCount >= targetWarmupFrames)
                    {
                        frameReadyTcs.TrySetResult(true);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (!ReferenceEquals(bgraBitmap, rawBitmap))
                {
                    bgraBitmap?.Dispose();
                }
            }
        };

        var startStatus = await reader.StartAsync().AsTask(cancellationToken).ConfigureAwait(false);
        if (startStatus != MediaFrameReaderStartStatus.Success)
        {
            return FailedSample(camera.Id, camera.Name, $"Could not start camera stream ({startStatus}).");
        }

        double? exposureEv = null;
        double? exposureMinEv = null;
        double? exposureMaxEv = null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2200));

            using (timeoutCts.Token.Register(() => frameReadyTcs.TrySetResult(false)))
            {
                await frameReadyTcs.Task.ConfigureAwait(false);
            }

            // Read live auto-exposure metadata while the stream is active and settled.
            TryReadExposure(mediaCapture, out exposureEv, out exposureMinEv, out exposureMaxEv);
        }
        finally
        {
            try
            {
                await reader.StopAsync().AsTask().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        byte[]? finalPixels;
        int w;
        int h;
        lock (frameLock)
        {
            finalPixels = capturedBytes;
            w = capturedWidth;
            h = capturedHeight;
        }

        if (finalPixels is null || w <= 0 || h <= 0)
        {
            return FailedSample(camera.Id, camera.Name, "Timed out waiting for a frame from the camera.");
        }

        var analysis = LuminanceAnalyzer.AnalyzeBgraFrame(
            finalPixels,
            w,
            h,
            settings,
            exposureEv,
            exposureMinEv,
            exposureMaxEv,
            currentScreenBrightness01);

        return new AmbientLightSample(
            CapturedAt: DateTimeOffset.Now,
            CameraId: camera.Id,
            CameraName: camera.Name,
            MeanLuma: analysis.MeanLuma,
            TrimmedLuma: analysis.TrimmedLuma,
            ExposureEv: exposureEv,
            AmbientLevel01: analysis.AmbientLevel01,
            SuggestedBrightness: analysis.SuggestedBrightness,
            AmbientLabel: analysis.AmbientLabel,
            Success: true,
            ErrorMessage: null,
            SkippedDueToPrivacy: false,
            BackgroundLuma: analysis.BackgroundLuma,
            CenterLuma: analysis.CenterLuma);
    }

    private static void TryReadExposure(
        MediaCapture capture,
        out double? currentEv,
        out double? minEv,
        out double? maxEv)
    {
        currentEv = null;
        minEv = null;
        maxEv = null;

        try
        {
            var exposure = capture.VideoDeviceController.Exposure;
            if (exposure.Capabilities.Supported && exposure.TryGetValue(out double value))
            {
                currentEv = value;
                minEv = exposure.Capabilities.Min;
                maxEv = exposure.Capabilities.Max;
            }
        }
        catch
        {
        }
    }

    private static bool IsLikelyInfraredCamera(string name)
    {
        return name.Contains("IR Camera", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Infrared", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(" IR", StringComparison.OrdinalIgnoreCase);
    }

    private static string FriendlyCameraError(Exception ex)
    {
        if (ex is COMException com)
        {
            // Common Media Foundation / access-denied / in-use HRESULTs.
            unchecked
            {
                if (com.HResult == (int)0x80070005)
                {
                    return "Camera permission denied in Windows Privacy settings.";
                }

                if (com.HResult == (int)0xC00D3704 || com.HResult == (int)0xC00D3E85 || com.HResult == (int)0x80070020)
                {
                    return "Camera is currently in use by another app.";
                }
            }
        }

        return $"Camera capture failed: {ex.Message}";
    }

    private static AmbientLightSample FailedSample(string id, string name, string error) => new(
        CapturedAt: DateTimeOffset.Now,
        CameraId: id,
        CameraName: name,
        MeanLuma: 0,
        TrimmedLuma: 0,
        ExposureEv: null,
        AmbientLevel01: 0,
        SuggestedBrightness: 50,
        AmbientLabel: "Unavailable",
        Success: false,
        ErrorMessage: error);
}
