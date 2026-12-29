using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>Stores a currency as its ISO 4217 code. An unknown code in the database throws when it is read.</summary>
public sealed class CurrencyConverter()
    : ValueConverter<Currency, string>(currency => currency.Code, code => Currency.FromCode(code).Value);
