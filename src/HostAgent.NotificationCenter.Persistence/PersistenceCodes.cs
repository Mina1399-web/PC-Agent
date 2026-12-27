namespace HostAgent.NotificationCenter.Persistence;

public static class PersistenceCodes
{
    public const string Success = "success";
    public const string NoChange = "no_change";
    public const string InputEmpty = "input_empty";
    public const string InputTooLarge = "input_too_large";
    public const string Malformed = "malformed";
    public const string VersionUnknown = "version_unknown";
    public const string DuplicateProperty = "duplicate_property";
    public const string UnknownProperty = "unknown_property";
    public const string PropertyMissing = "property_missing";
    public const string PropertyNull = "property_null";
    public const string PropertyInvalid = "property_invalid";
    public const string PreferencesInvalid = "preferences_invalid";
    public const string RequestMissing = "request_missing";
    public const string ConfirmationMissing = "confirmation_missing";
    public const string ConfirmationRequired = "confirmation_required";
    public const string TargetInvalid = "target_invalid";
    public const string RevisionInvalid = "revision_invalid";
    public const string TargetMismatch = "target_mismatch";
    public const string RevisionConflict = "revision_conflict";
    public const string ProposedBytesMismatch = "proposed_bytes_mismatch";
    public const string Missing = "missing";
    public const string Corrupt = "corrupt";
    public const string Denied = "denied";
    public const string Uncertain = "uncertain";
    public const string Unavailable = "unavailable";
    public const string Canceled = "canceled_no_write";
    public const string NotCommitted = "not_committed";
    public const string PostCommitUncertain = "post_commit_uncertain";
}
