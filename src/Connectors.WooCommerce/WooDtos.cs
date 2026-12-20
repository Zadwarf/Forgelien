using System.Text.Json.Serialization;

namespace Connectors.WooCommerce;

// DTO propres à WooCommerce REST v3. Jamais partagés avec le reste de la solution.

public sealed class WooMeta
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("value")] public object? Value { get; set; }
}

public sealed class WooProduct
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
}

public sealed class WooProductWrite
{
    [JsonPropertyName("sku"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Sku { get; set; }
    [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; set; }
    [JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Type { get; set; }
    [JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Status { get; set; }
    [JsonPropertyName("regular_price"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RegularPrice { get; set; }
    [JsonPropertyName("manage_stock"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ManageStock { get; set; }
    [JsonPropertyName("stock_quantity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? StockQuantity { get; set; }
    [JsonPropertyName("weight"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Weight { get; set; }
    [JsonPropertyName("tax_class"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TaxClass { get; set; }
    [JsonPropertyName("attributes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<WooAttribute>? Attributes { get; set; }
}

/// <summary>Attribut local d'un produit variable (axe de gamme ou « Conditionnement »).</summary>
public sealed class WooAttribute
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("visible")] public bool Visible { get; set; } = true;
    [JsonPropertyName("variation")] public bool Variation { get; set; } = true;
    [JsonPropertyName("options")] public List<string> Options { get; set; } = new();
}

public sealed class WooVariationAttribute
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("option")] public string Option { get; set; } = "";
}

public sealed class WooVariation
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("sku")] public string? Sku { get; set; }
}

public sealed class WooVariationWrite
{
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Id { get; set; }
    [JsonPropertyName("sku"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Sku { get; set; }
    [JsonPropertyName("regular_price"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RegularPrice { get; set; }
    [JsonPropertyName("manage_stock"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ManageStock { get; set; }
    [JsonPropertyName("stock_quantity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? StockQuantity { get; set; }
    [JsonPropertyName("tax_class"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TaxClass { get; set; }
    [JsonPropertyName("attributes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<WooVariationAttribute>? Attributes { get; set; }
}

public sealed class WooVariationBatch
{
    [JsonPropertyName("create")] public List<WooVariationWrite> Create { get; set; } = new();
    [JsonPropertyName("update")] public List<WooVariationWrite> Update { get; set; } = new();
    [JsonPropertyName("delete")] public List<long> Delete { get; set; } = new();
}

public sealed class WooVariationBatchItem
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    [JsonPropertyName("error")] public System.Text.Json.JsonElement? Error { get; set; }
}

public sealed class WooVariationBatchResult
{
    [JsonPropertyName("create")] public List<WooVariationBatchItem>? Create { get; set; }
    [JsonPropertyName("update")] public List<WooVariationBatchItem>? Update { get; set; }
}

public sealed class WooAddress
{
    [JsonPropertyName("first_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FirstName { get; set; }
    [JsonPropertyName("last_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastName { get; set; }
    [JsonPropertyName("company"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Company { get; set; }
    [JsonPropertyName("address_1"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Address1 { get; set; }
    [JsonPropertyName("address_2"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Address2 { get; set; }
    [JsonPropertyName("city"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? City { get; set; }
    [JsonPropertyName("postcode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Postcode { get; set; }
    [JsonPropertyName("country"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Country { get; set; }
    [JsonPropertyName("email"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; set; }
    [JsonPropertyName("phone"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Phone { get; set; }
}

public sealed class WooCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
}

public sealed class WooCustomerWrite
{
    [JsonPropertyName("email"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Email { get; set; }
    [JsonPropertyName("first_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FirstName { get; set; }
    [JsonPropertyName("last_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastName { get; set; }
    [JsonPropertyName("username"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Username { get; set; }
    [JsonPropertyName("billing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WooAddress? Billing { get; set; }
    [JsonPropertyName("shipping"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WooAddress? Shipping { get; set; }
    [JsonPropertyName("meta_data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<WooMeta>? MetaData { get; set; }
}

public sealed class WooLineItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    [JsonPropertyName("quantity")] public decimal Quantity { get; set; }
    [JsonPropertyName("subtotal")] public decimal Subtotal { get; set; }

    /// <summary>Total HT de la ligne après remises.</summary>
    [JsonPropertyName("total")] public decimal Total { get; set; }
}

public sealed class WooShippingLine
{
    [JsonPropertyName("method_title")] public string? MethodTitle { get; set; }
    [JsonPropertyName("total")] public decimal Total { get; set; }
}

public sealed class WooFeeLine
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("total")] public decimal Total { get; set; }
}

public sealed class WooOrder
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("number")] public string Number { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("currency")] public string Currency { get; set; } = "EUR";
    [JsonPropertyName("date_created")] public DateTime? DateCreated { get; set; }
    [JsonPropertyName("total")] public decimal Total { get; set; }
    [JsonPropertyName("shipping_total")] public decimal ShippingTotal { get; set; }
    [JsonPropertyName("customer_id")] public long CustomerId { get; set; }
    [JsonPropertyName("customer_note")] public string? CustomerNote { get; set; }
    [JsonPropertyName("payment_method")] public string? PaymentMethod { get; set; }
    [JsonPropertyName("payment_method_title")] public string? PaymentMethodTitle { get; set; }
    [JsonPropertyName("transaction_id")] public string? TransactionId { get; set; }
    [JsonPropertyName("billing")] public WooAddress Billing { get; set; } = new();
    [JsonPropertyName("shipping")] public WooAddress Shipping { get; set; } = new();
    [JsonPropertyName("line_items")] public List<WooLineItem> LineItems { get; set; } = new();
    [JsonPropertyName("shipping_lines")] public List<WooShippingLine> ShippingLines { get; set; } = new();
    [JsonPropertyName("fee_lines")] public List<WooFeeLine> FeeLines { get; set; } = new();
    [JsonPropertyName("meta_data")] public List<WooMeta> MetaData { get; set; } = new();
}

public sealed class WooOrderUpdate
{
    [JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Status { get; set; }
    [JsonPropertyName("meta_data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<WooMeta>? MetaData { get; set; }
}

public sealed class WooOrderNote
{
    [JsonPropertyName("note")] public string Note { get; set; } = "";
    [JsonPropertyName("customer_note")] public bool CustomerNote { get; set; }
}

public sealed class WooPaymentGateway
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
}
