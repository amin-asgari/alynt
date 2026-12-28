using System;

namespace Alynt.Desktop.ViewModels;

public enum NoticeSeverity
{
    Informational,
    Success,
    Warning,
    Error,
}

public sealed record UserNotice(
    NoticeSeverity Severity,
    string Title,
    string Message);
