using System.Windows.Controls;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckInterfaceLocale(LocalStore store, BookDocument book)
    {
        var window = new MainWindow();
        window.Show();
        Pump();
        Call(typeof(MainWindow), window, "OpenDocument", book, "zh-Hans");
        var heading = Get<TextBlock>(window, "BookHeading");
        var text = WorkText(window).Text;
        var locale = Get<ComboBox>(window, "InterfaceLanguage");
        Get<RadioButton>(window, "SettingsTab").IsChecked = true;
        var services = Get<ComboBox>(window, "Services");
        services.SelectedIndex = 0;
        var swatch = Get<Panel>(window, "ThemeSwatches").Children[0];
        var library = Get<RadioButton>(window, "LibraryTab");
        locale.SelectedValue = "en";
        Pump();
        Require(library.Content is "Library" && window.Title == "Verso · Book Translation Studio",
            "interface language updates controls and window title in place");
        Require(heading.Text == book.Title && WorkText(window).Text == text &&
            Get<ComboBox>(window, "Languages").SelectedValue is "zh-Hans",
            "switching interface language leaves book text and target language unchanged");
        Require(store.ReadSetting<string>("interface-language") == "en", "English choice persisted");
        Require(Descendants<TextBlock>(services).Any(item => item.Text == "ChatGPT · Account") &&
            ReferenceEquals(swatch, Get<Panel>(window, "ThemeSwatches").Children[0]),
            "visible provider labels change language while preserving settings controls");
        locale.SelectedValue = "fr";
        Pump();
        Require(Get<RadioButton>(window, "MaterialsTab").Content is "Glossaire" &&
            store.ReadSetting<string>("interface-language") == "fr", "French labels and setting");
        Get<RadioButton>(window, "WorkbenchTab").IsChecked = true;
        Require(Get<TextBlock>(window, "NavTitle").Text.Contains("Chapitres"), "returning to a hidden page refreshes its locale");
        Get<RadioButton>(window, "MaterialsTab").IsChecked = true;
        var register = Get<ComboBox>(window, "MaterialRegister").Items[1];
        Require((string)register.GetType().GetProperty("Label")!.GetValue(register)! == "Soutenu",
            "returning to the glossary uses the latest interface language");
        window.Close();

        var restored = new MainWindow();
        Require(Get<ComboBox>(restored, "InterfaceLanguage").SelectedValue is "fr" &&
                Get<RadioButton>(restored, "MaterialsTab").Content is "Glossaire",
            "reopening restores the selected interface language");
        Get<ComboBox>(restored, "InterfaceLanguage").SelectedValue = "zh-Hans";
        restored.Close();
    }
}
