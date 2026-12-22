namespace MarketplaceHub.Infrastructure.Push;

// The installation's APNs setup (ApnsKey reads it). The two ids are no secret; of the key only the path of its file is a setting, never
// the key itself, so an environment listing shows nothing secret.
public sealed class ApnsOptions
{
    public const string SectionName = "Push:Apns";

    // The app's bundle id, which is the topic of every push.
    public string Topic { get; set; } = "com.ravencia.panel";
    public string? KeyId { get; set; }
    public string? TeamId { get; set; }
    public string? PrivateKeyPath { get; set; }
}
