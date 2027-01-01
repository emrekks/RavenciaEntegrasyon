using System.Text;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// A label answer's ZPL parcels as one print job. Each parcel is decoded before they are joined: base64 texts put end to end are no base64
// where one carries padding, and a label of several parcels could not be opened (scan 1 Jan 2027).
internal static class HepsiburadaZplLabel
{
    internal static byte[] Joined(IEnumerable<string> parcels, bool encoded)
    {
        var joined = Encoding.UTF8.GetBytes(string.Join('\n', parcels.Select(parcel =>
            parcel.TrimStart().StartsWith("^XA", StringComparison.Ordinal) ? parcel : Encoding.UTF8.GetString(Convert.FromBase64String(parcel)))));
        return encoded ? Encoding.ASCII.GetBytes(Convert.ToBase64String(joined)) : joined;
    }
}
