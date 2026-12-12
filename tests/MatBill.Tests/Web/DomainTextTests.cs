using System.Text.Json;
using MatBill.Domain.Billing;

namespace MatBill.Tests.Web;

/// <summary>The texts of the domain package's number-range problems (NumberPattern.Texts, which MatBill Desktop shows) are the catalog's (Resources/Texts/NumberPattern.json).</summary>
public sealed class DomainTextTests
{
    [Fact]
    public void The_texts_of_NumberPattern_are_the_catalogs()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MatBill.slnx")))
        {
            directory = directory.Parent;
        }

        var file = Path.Combine(directory!.FullName, "src", "MatBill", "Resources", "Texts", "NumberPattern.json");
        var catalog = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file))!;
        Assert.Equal(catalog.Keys.Order(StringComparer.Ordinal), NumberPattern.Texts.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, (en, de)) in NumberPattern.Texts)
        {
            Assert.Equal(catalog[key]["en"], en);
            Assert.Equal(catalog[key]["de"], de);
        }

        Assert.Equal("Das Muster darf nicht leer sein.", NumberPattern.Describe(NumberPattern.Problem("")!));
    }
}
