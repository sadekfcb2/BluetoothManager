namespace BluetoothManager.Core.Enums;

/// <summary>
/// Documented Windows API mechanism used for a connection or disconnection attempt.
/// </summary>
public enum ConnectionMechanismType
{
    None = 0,
    CoreAudioBtKsProperty = 1,
    WinRtAudioPlaybackConnection = 2,
    WinRtBleGattSession = 3,
    WinRtClassicRfcomm = 4,
    Unsupported = 5
}
