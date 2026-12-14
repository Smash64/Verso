using System.Windows;
using System.Windows.Controls;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckProgressiveReading(LocalStore store, BookDocument book)
    {
        const string target = "it";
        var window = new MainWindow();
        window.Show();
        Call(typeof(MainWindow), window, "OpenDocument", book, target);
        Get<ComboBox>(window, "Filters").SelectedIndex = 0;
        var p = book.Chapters[0].Paragraphs[0];
        var saved = new SavedParagraph(p.Id, p.CreatePlainDraft("Capitolo primo"), false, "machine:test", DateTimeOffset.UtcNow);
        store.SaveMissingParagraphs(book.Id, target, [saved]);
        Call(typeof(MainWindow), window, "ApplyCommittedDrafts", book, target, new[] { saved });
        Require(WorkText(window).Text == saved.Text, "progressive translation");
        var languages = Get<ComboBox>(window, "Languages");
        languages.SelectedValue = "ko";
        Require(WorkText(window).Text == "" && WorkText(window, true).Text == p.Text, "empty language");
        languages.SelectedValue = target;
        Require(WorkText(window).Text == saved.Text, "language restored");
        store.SaveParagraph(book.Id, target, saved with { TextRuns = p.CreatePlainDraft("Il primo capitolo"), Reviewed = true });
        Call(typeof(MainWindow), window, "RefreshAfterJob", book, target);
        Require(WorkText(window).Text == "Il primo capitolo", "job completion reflects changes");
        store.SaveSetting($"material:{book.Id}:ja", "invalid fixture");
        languages.SelectedValue = "ja";
        Require((string)languages.SelectedValue == target && WorkText(window).Text == "Il primo capitolo", "invalid edition rollback");
        window.Close();
    }
}
