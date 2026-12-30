using System;
using System.Globalization;
using System.IO;
using Unison.Studio;
using Unison.Studio.Localization;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class StudioSettingsTests
{
    [Fact]
    public void Failed_write_does_not_replace_the_last_saved_draft()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(folder.FullName, "settings.json");
            var settings = new FileSettings(file);
            settings.Set("draft", "saved");
            Directory.CreateDirectory(file + ".tmp");
            Assert.ThrowsAny<UnauthorizedAccessException>(() => settings.Set("draft", "changed"));
            Assert.Equal("saved", settings.Get("draft"));
            Assert.Equal("saved", new FileSettings(file).Get("draft"));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Forget_removes_only_the_selected_account()
    {
        var settings = new MemorySettings();
        settings.Set("recordings:alice:app", "a");
        settings.Set("recordings:alice2:app", "b");
        settings.RemovePrefix("recordings:alice:");
        Assert.Null(settings.Get("recordings:alice:app"));
        Assert.Equal("b", settings.Get("recordings:alice2:app"));
    }

    [Theory]
    [InlineData("es-ES", "Guardar borrador", "Inicio")]
    [InlineData("es-MX", "Guardar borrador", "Inicio")]
    [InlineData("en-US", "Save draft", "Home")]
    [InlineData("fr-FR", "Save draft", "Home")]
    public void Labels_follow_ui_culture(string culture, string save, string home)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(save, UiText.SaveDraft);
            Assert.Equal(home, UiText.Home);
            if (culture.StartsWith("es-", StringComparison.Ordinal))
            {
                Assert.Equal("Suite de pruebas", UiText.TestSuite);
                Assert.Equal("Suites de pruebas", UiText.TestSuites);
                Assert.Equal("Todas las suites", UiText.AllSuites);
                Assert.Equal("Ejecutar", UiText.Run);
                Assert.Equal("Ejecución", UiText.RunNoun);
                Assert.Equal(UiText.AddCheck, UiText.AddVerification);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
