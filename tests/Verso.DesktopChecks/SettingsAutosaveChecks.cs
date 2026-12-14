using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckSettingsAutosave(LocalStore store)
    {
        var previous = store.ReadSetting<JsonObject>("preferences");
        store.SaveSetting("preferences", new { SelectedService = "openai", Profiles = new { } });
        var window = new MainWindow();
        window.Show();
        Pump();
        try
        {
            var settings = Get<RadioButton>(window, "SettingsTab");
            var library = Get<RadioButton>(window, "LibraryTab");
            var services = Get<ComboBox>(window, "Services");
            var models = Get<ComboBox>(window, "Models");
            var endpoint = Get<TextBox>(window, "ApiBase");
            const string address = "http://localhost:9999/v1";

            settings.IsChecked = true;
            Require(Get<TextBlock>(window, "WorkspacePath").Text == store.DataDirectory &&
                Get<DockPanel>(window, "PendingMove").Visibility == Visibility.Collapsed,
                "settings show the active workspace separately from the material mirror");
            services.SelectedIndex = 6;
            endpoint.Text = address;
            models.Text = "fixture-custom";
            services.SelectedIndex = 1;
            Require(Field("custom", "Model") == "fixture-custom" && Field("custom", "Endpoint") == address,
                "switching services saves the previous service's model and endpoint");
            Require(ActiveService() == "openai", "browsing other services does not change the active service");

            models.Text = "fixture-agy";
            Get<TextBox>(window, "AgyPath").Text = @"C:\Fixture\agy.exe";
            library.IsChecked = true;
            Require(ActiveService() == "agy" && Field("agy", "Model") == "fixture-agy" &&
                Field("agy", "Executable") == @"C:\Fixture\agy.exe", "leaving settings commits the selected service model and path");
            Require(Get<ComboBox>(window, "WorkbenchModel").Text.Contains("fixture-agy"), "autosave immediately updates the workbench model");

            settings.IsChecked = true;
            services.SelectedIndex = 6;
            Require(models.Text == "fixture-custom" && endpoint.Text == address, "revisiting a service restores its own settings");
            endpoint.Text = "invalid-address";
            services.SelectedIndex = 1;
            Require(services.SelectedIndex == 6 && endpoint.Text == "invalid-address", "an invalid custom endpoint preserves the current service draft");
            library.IsChecked = true;
            Require(settings.IsChecked == true && ActiveService() == "agy" && Field("custom", "Endpoint") == address,
                "an invalid custom endpoint does not replace working settings");
            endpoint.Text = address;
            models.Text = "fixture-on-close";
            window.Close();
            Require(ActiveService() == "custom" && Field("custom", "Model") == "fixture-on-close",
                "closing from Settings saves the selected model");
        }
        finally
        {
            if (window.IsLoaded)
            {
                Get<TextBox>(window, "ApiBase").Text = "";
                window.Close();
            }
            store.SaveSetting("preferences", previous);
        }

        JsonObject? ReadPreferences() => store.ReadSetting<JsonObject>("preferences");
        string? ActiveService() => ReadPreferences()?["SelectedService"]?.GetValue<string>();
        string? Field(string service, string name) => ReadPreferences()?["Profiles"]?[service]?[name]?.GetValue<string>();
    }
}
