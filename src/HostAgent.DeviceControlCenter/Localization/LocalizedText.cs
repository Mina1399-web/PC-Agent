namespace HostAgent.DeviceControlCenter.Localization;

public readonly record struct LocalizedText(string English, string Czech, string German);

public sealed record InterfaceLanguage(string Code, string NativeName);
