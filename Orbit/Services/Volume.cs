using System;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Serilog;

namespace Orbit.Services;

// Volume mestre da saída padrão (Core Audio via NAudio.Wasapi). Criado só com a aba
// Controles visível; Dispose solta os callbacks do Windows.
// followDefault: avisa (OutputChanged) quando a saída padrão troca — quem usa recria o Volume na saída nova.
public sealed class Volume : IDisposable, IMMNotificationClient
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDevice? _device;
    private readonly bool _following;

    // (0–100, mudo). Vem de thread do Windows — quem assina volta pro dispatcher.
    public event Action<double, bool>? Changed;

    // Saída padrão trocou (fone conectou, troca nas Configurações). Thread do COM — quem assina volta pro dispatcher.
    public event Action? OutputChanged;

    public Volume(bool followDefault = false)
    {
        if (followDefault)
            try { _enumerator.RegisterEndpointNotificationCallback(this); _following = true; }
            catch (Exception ex) { Log.Warning(ex, "Volume: sem aviso de troca de saída"); }
        try
        {
            _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _device.AudioEndpointVolume.OnVolumeNotification += OnNotify;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Sem dispositivo de áudio padrão");
        }
    }

    public bool Available => _device is not null;
    public double Percent => _device is null ? 0 : ToPercent(_device.AudioEndpointVolume.MasterVolumeLevelScalar);
    public bool Muted => _device?.AudioEndpointVolume.Mute ?? false;

    public void SetPercent(double percent)
    {
        if (_device is not null) _device.AudioEndpointVolume.MasterVolumeLevelScalar = ToScalar(percent);
    }

    public void ToggleMute()
    {
        if (_device is not null) _device.AudioEndpointVolume.Mute = !_device.AudioEndpointVolume.Mute;
    }

    private void OnNotify(AudioVolumeNotificationData data) => Changed?.Invoke(ToPercent(data.MasterVolume), data.Muted);

    public static double ToPercent(float scalar) => Math.Round(Math.Clamp(scalar, 0f, 1f) * 100);
    public static float ToScalar(double percent) => (float)(Math.Clamp(percent, 0, 100) / 100);

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia && _device?.ID != defaultDeviceId) OutputChanged?.Invoke();
    }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        if (_following) try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        if (_device is not null)
        {
            _device.AudioEndpointVolume.OnVolumeNotification -= OnNotify;
            _device.Dispose();
        }
        _enumerator.Dispose();
    }
}
