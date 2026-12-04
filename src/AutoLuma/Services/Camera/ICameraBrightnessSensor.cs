using AutoLuma.Models;

namespace AutoLuma.Services.Camera;

public interface ICameraBrightnessSensor
{
    Task<IReadOnlyList<CameraDeviceInfo>> GetAvailableCamerasAsync(CancellationToken cancellationToken = default);
    Task<AmbientLightSample> CaptureSampleAsync(CameraSettings settings, CancellationToken cancellationToken = default);
}
