using System.Text;

namespace HostAgent.AutomationCenter;

public sealed record TargetIdentity(string Id, TargetKind Kind, string DisplayName)
{
    public const int MaxIdLength = 128;
    public const int MaxDisplayNameLength = 80;

    public bool IsValid(out string errorKey)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > MaxIdLength || !Enum.IsDefined(Kind))
        {
            errorKey = "Automation.Validation.InvalidTargetIdentity";
            return false;
        }

        if (!Id.StartsWith(AutomationConstants.SyntheticTargetPrefix, StringComparison.Ordinal) || !HasOnlyBoundedAscii(Id))
        {
            errorKey = "Automation.Validation.InvalidTargetIdentity";
            return false;
        }

        if (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > MaxDisplayNameLength || HasControlCharacter(DisplayName))
        {
            errorKey = "Automation.Validation.InvalidTargetIdentity";
            return false;
        }

        errorKey = string.Empty;
        return true;
    }

    private static bool HasOnlyBoundedAscii(string value)
    {
        foreach (var character in value)
        {
            if (character is < (char)33 or > (char)126)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasControlCharacter(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                return true;
            }
        }

        return false;
    }
}
