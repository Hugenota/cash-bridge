using System.Collections;
using System.Globalization;
using System.Resources;
using CashBridge.Ui;

namespace CashBridge.ComponentTests;

public sealed class TranslationTests
{
    private static readonly ResourceManager Texts = new(typeof(UiTexts));

    [Fact]
    public void Languages_compared_haveTheSameTexts() =>
        KeysOf("pl").ShouldBe(KeysOf(string.Empty), ignoreOrder: true);

    [Fact]
    public void Statuses_compared_allHaveText() =>
        Enum.GetNames<TransactionStatus>().Select(name => $"Status_{name}").Except(KeysOf(string.Empty)).ShouldBeEmpty();

    private static List<string> KeysOf(string language) =>
        [.. Texts.GetResourceSet(CultureInfo.GetCultureInfo(language), createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().Select(entry => (string)entry.Key)];
}
