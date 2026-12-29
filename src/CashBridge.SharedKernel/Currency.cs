using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Json;

namespace CashBridge.SharedKernel;

/// <summary>An ISO 4217 currency supported by the platform. Every supported currency has two decimal places.</summary>
[JsonConverter(typeof(CurrencyJsonConverter))]
public sealed record Currency
{
    public static readonly Currency PLN = new("PLN");
    public static readonly Currency EUR = new("EUR");

    // Private, so an unsupported currency cannot be created.
    private Currency(string code) => Code = code;

    public string Code { get; }

    public static Result<Currency> FromCode(string? code) => code switch
    {
        "PLN" => PLN,
        "EUR" => EUR,
        _ => new Error("unsupported_currency", "The currency is not supported. Use PLN or EUR."),
    };

    public override string ToString() => Code;
}
