namespace MarketplaceHub.Infrastructure.Push;

// The part of the APNs setup that is no secret: the app's bundle id, which is the topic of every push. The key and its two ids are the
// owner's, entered in the panel and stored protected.
public sealed class ApnsOptions
{
    public const string SectionName = "Push:Apns";

    public string Topic { get; set; } = "com.ravencia.panel";
}
