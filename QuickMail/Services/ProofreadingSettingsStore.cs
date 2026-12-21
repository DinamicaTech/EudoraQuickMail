using System.IO;
using System.Text.Json;

namespace QuickMail.Services;

public enum ProofreadingProviderKind { Online, Local }

public sealed class ProofreadingSettingsStore(ProfileContext profile)
{
    private string SettingsPath => Path.Combine(profile.ProfileDir, "proofreading.json");
    private string OnlineConsentPath => Path.Combine(profile.ProfileDir, "proofreading-online-consent.json");

    public ProofreadingProviderKind Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return ProofreadingProviderKind.Online;
            var value = JsonSerializer.Deserialize<ProofreadingProviderKind>(File.ReadAllText(SettingsPath));
            return Enum.IsDefined(value) ? value : ProofreadingProviderKind.Online;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return ProofreadingProviderKind.Online; }
    }

    public void Save(ProofreadingProviderKind provider)
    {
        Directory.CreateDirectory(profile.ProfileDir);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(provider));
    }

    /// <summary>Remember an explicit yes to sending future draft text to the public API.</summary>
    public bool HasOnlineConsent()
    {
        try
        {
            return File.Exists(OnlineConsentPath) &&
                JsonSerializer.Deserialize<bool>(File.ReadAllText(OnlineConsentPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return false; }
    }

    public void SaveOnlineConsent()
    {
        Directory.CreateDirectory(profile.ProfileDir);
        File.WriteAllText(OnlineConsentPath, JsonSerializer.Serialize(true));
    }
}
