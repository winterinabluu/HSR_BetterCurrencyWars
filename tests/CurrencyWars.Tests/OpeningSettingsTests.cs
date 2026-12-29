using System.Text.Json;
using CurrencyWars.Core;

namespace CurrencyWars.Tests;

public sealed class OpeningSettingsTests
{
    [Theory]
    [InlineData("甲,乙,丙,丁", true, false)]
    [InlineData("甲,乙,丙,丁,甲·", true, false)]
    [InlineData("甲,乙,丙,丁,戊", false, false)]
    [InlineData("甲,乙,丙,丁,戊", true, true)]
    public void OverfullAllSelectionOnlyRequiresConfirmation(string required, bool all, bool confirm)
    {
        var settings = new OpeningSettings { RequiredModifiers = required, RequireAllModifiers = all };
        settings.Validate();
        Assert.Equal(confirm, settings.RequiresModifierCountConfirmation);
        Assert.DoesNotContain(nameof(OpeningSettings.RequiresModifierCountConfirmation), JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"revision":5,"modifiers":[],"investments":["甲"]}""")]
    public void CorruptCatalogIsReportedWithoutReplacingAValidCatalog(string broken)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string valid = Path.Combine(directory.FullName, "valid.json");
            string invalid = Path.Combine(directory.FullName, "invalid.json");
            File.WriteAllText(valid, """{"revision":3,"modifiers":["乙"],"investments":["甲"]}""");
            File.WriteAllText(invalid, broken);
            var errors = new List<Exception>();
            var good = OpeningCatalog.TryLoad(valid, errors.Add);
            Assert.NotNull(good);
            Assert.Empty(errors);
            Assert.Null(OpeningCatalog.TryLoad(invalid, errors.Add));
            Assert.Single(errors);
            Assert.Equal(3, good.Revision);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
