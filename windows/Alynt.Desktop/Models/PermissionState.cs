using System;

namespace Alynt.Desktop.Models;

public enum PermissionState
{
    Unknown,
    Requested,
    Granted,
    Denied,
    Revoked,
}

public static class PermissionStateExtensions
{
    public static string ToWireName(this PermissionState state) => state switch
    {
        PermissionState.Unknown => "unknown",
        PermissionState.Requested => "requested",
        PermissionState.Granted => "granted",
        PermissionState.Denied => "denied",
        PermissionState.Revoked => "revoked",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };
}
