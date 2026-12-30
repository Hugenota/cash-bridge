using System.Collections;
using System.Globalization;
using System.Resources;
using CashBridge.Ui;

namespace CashBridge.ComponentTests;

public sealed class TextTests
{
    [Fact]
    public void Statuses_compared_allHaveText()
    {
        var texts = new ResourceManager(typeof(UiTexts))
            .GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().Select(entry => (string)entry.Key);

        Enum.GetNames<TransactionStatus>().Select(name => $"Status_{name}").Except(texts).ShouldBeEmpty();
    }
}
