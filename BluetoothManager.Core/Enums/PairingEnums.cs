namespace BluetoothManager.Core.Enums;

/// <summary>
/// Interactive pairing verification mode requested by Windows during explicit user-initiated pairing.
/// </summary>
public enum PairingCeremonyKind
{
    ConfirmOnly = 0,
    ConfirmPinMatch = 1,
    DisplayPin = 2,
    ProvidePin = 3
}

/// <summary>
/// Outcome status of an explicit user-initiated Bluetooth pairing operation.
/// </summary>
public enum PairingResultStatus
{
    Paired = 0,
    AlreadyPaired = 1,
    NotReadyToPair = 2,
    NotPaired = 3,
    ConnectionRejected = 4,
    TooManyConnections = 5,
    HardwareFailure = 6,
    AuthenticationTimeout = 7,
    AuthenticationNotAllowed = 8,
    AuthenticationFailure = 9,
    NoSupportedProfiles = 10,
    ProtectionLevelCouldNotBeMet = 11,
    AccessDenied = 12,
    InvalidCeremonyData = 13,
    PairingCanceled = 14,
    OperationAlreadyInProgress = 15,
    RequiredHandlerNotRegistered = 16,
    RejectedByHandler = 17,
    RemoteDeviceHasAssociation = 18,
    Failed = 19,
    RadioUnavailable = 20
}
