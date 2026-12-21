using System.Text.Json;
using static MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient;

namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// The customer snapshot of a Shopify order (ShopifyHttpClient.MapOrder): the order's customer when Shopify sent one, else the
// name on its shipping or billing address, with the order's own e-mail and phone behind, and the E-Arşiv internet sale facts.
internal static class ShopifyOrderCustomer
{
    internal static string CustomerJson(JsonElement order, string? shopUrl)
    {
        var orderEmail = order.TryGetProperty("email", out var orderEmailElement) && orderEmailElement.ValueKind == JsonValueKind.String ? orderEmailElement.GetString() : null;
        var orderPhone = order.TryGetProperty("phone", out var orderPhoneElement) && orderPhoneElement.ValueKind == JsonValueKind.String ? orderPhoneElement.GetString() : null;
        var customer = order.TryGetProperty("customer", out var customerElement) ? customerElement : default;
        var shippingAddress = order.TryGetProperty("shippingAddress", out var shippingAddressElement) && shippingAddressElement.ValueKind == JsonValueKind.Object ? shippingAddressElement : default;
        var billingAddress = order.TryGetProperty("billingAddress", out var billingAddressElement) && billingAddressElement.ValueKind == JsonValueKind.Object ? billingAddressElement : default;
        var addressFirstName = TextValue(shippingAddress, "firstName") ?? TextValue(billingAddress, "firstName");
        var addressLastName = TextValue(shippingAddress, "lastName") ?? TextValue(billingAddress, "lastName");
        var addressName = TextValue(shippingAddress, "name") ?? TextValue(billingAddress, "name") ?? JoinName(addressFirstName, addressLastName);
        var customerJson = customer.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Serialize(new
            {
                id = TextValue(customer, "id"),
                customerName = TextValue(customer, "displayName") ?? JoinName(TextValue(customer, "firstName"), TextValue(customer, "lastName")),
                customerFirstName = TextValue(customer, "firstName"),
                customerLastName = TextValue(customer, "lastName"),
                email = NestedText(customer, "defaultEmailAddress", "emailAddress") ?? TextValue(customer, "email") ?? orderEmail,
                phone = NestedText(customer, "defaultPhoneNumber", "phoneNumber") ?? TextValue(customer, "phone") ?? orderPhone
            })
            : JsonSerializer.Serialize(new
            {
                customerName = addressName,
                customerFirstName = addressFirstName,
                customerLastName = addressLastName,
                email = orderEmail,
                phone = orderPhone
            });
        customerJson = WithInternetSaleFacts(customerJson, order, shopUrl);
        return customerJson;
    }
}
