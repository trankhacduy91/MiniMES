using MiniMes.Domain.Common;

namespace MiniMes.Domain.Integration;

// What a person did to an interface message by hand (rule I14). Stored on the message and audited.
public enum ManualAction { Reprocess, Resend, Resolve }

// Small checks shared by InboxMessage and OutboxMessage.
internal static class Messages
{
    public const int ByMaxLength = 100;
    public const int ReasonMaxLength = 500;

    public static string Required(string? value, int maxLength, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new DomainException($"{name} is required.");
        var v = value.Trim();
        if (v.Length > maxLength) throw new DomainException($"{name} must be at most {maxLength} characters.");
        return v;
    }

    // Error texts come from exceptions and the ERP: cut them instead of failing on a long stack message.
    public static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
