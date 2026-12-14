using System.IO.Compression;
using System.Text.Json;
using Verso.Core;

internal static class SelectionChecks
{
    internal static void Run()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path;
        var store = new LocalStore(Path.Combine(path, "store"));
        var first = Import("delete");
        var second = Import("keep");
        var third = Import("unexpected-copy");
        var original = first.OriginalPath!;
        var originalBytes = File.ReadAllBytes(original);
        var paragraph = first.Chapters[0].Paragraphs[0];
        var saved = new SavedParagraph(paragraph.Id, paragraph.CreatePlainDraft("第一章"), true, "manual", DateTimeOffset.UtcNow);
        store.SaveParagraph(first.Id, "zh-Hans", saved);
        var output = Path.Combine(path, "export.epub");
        EpubService.Export(first, "zh-Hans", output, store.ReadEdition(first.Id, "zh-Hans"));
        var exportedBytes = File.ReadAllBytes(output);
        store.SaveSetting("cursor:" + first.Id, "first cursor");
        store.SaveSetting($"material:{first.Id}:zh-hans", "first glossary");
        store.SaveSetting($"bookmarks:{first.Id}:zh-hans", "first bookmarks");
        store.SaveSetting($"candidate:{first.Id}:zh-hans:{paragraph.Id}", "single paragraph candidate");
        store.SaveSetting("cursor:" + second.Id, "second cursor");
        store.SaveSetting("jobs", new[]
        {
            new { Id = "remove-job", BookId = first.Id },
            new { Id = "remove-with-book", BookId = first.Id },
            new { Id = "keep-job", BookId = second.Id }
        });
        store.SaveSetting("active-job-checkpoint", new { Id = "keep-job", Spend = 1 });
        store.SaveSetting("job-candidates:remove-job", "queued candidate");
        store.SaveSetting("job-candidates:remove-with-book", "other queued candidate");

        store.DeleteTasks(new HashSet<string> { "remove-job" });
        Require(store.ReadEdition(first.Id, "zh-Hans").ContainsKey(paragraph.Id) &&
            store.ReadHistory(first.Id, "zh-Hans", paragraph.Id).Count == 1, "deleting a task preserves book translations");
        Require(store.ReadSetting<string>("job-candidates:remove-job") is null &&
            store.ReadSetting<JsonElement>("active-job-checkpoint").GetProperty("Id").GetString() == "keep-job",
            "deleting a task clears only its own candidates and checkpoint");

        // A file imported over an unexpected replacement must never be deleted as an app-managed copy.
        File.Copy(output, third.SourcePath, overwrite: true);
        var removed = store.DeleteLibraryBooks(new HashSet<string> { first.Id, third.Id });
        Require(removed == (2, 1), "deleting two books reports the one modified workspace copy");
        Require(store.ListBooks().Select(book => book.Id).SequenceEqual([second.Id]) && !File.Exists(first.SourcePath) &&
            File.Exists(third.SourcePath) && File.ReadAllBytes(original).SequenceEqual(originalBytes) &&
            File.ReadAllBytes(output).SequenceEqual(exportedBytes), "removal preserves external EPUBs, exports and unrelated books");
        Require(store.ReadEdition(first.Id, "zh-Hans").Count == 0 && store.ReadHistory(first.Id, "zh-Hans", paragraph.Id).Count == 0 &&
            store.ReadSetting<string>($"material:{first.Id}:zh-hans") is null &&
            store.ReadSetting<string>($"bookmarks:{first.Id}:zh-hans") is null &&
            store.ReadSetting<string>($"candidate:{first.Id}:zh-hans:{paragraph.Id}") is null &&
            store.ReadSetting<string>("cursor:" + first.Id) is null && store.ReadSetting<string>("cursor:" + second.Id) == "second cursor",
            "book deletion removes all scoped workspace records");
        Require(store.ReadSetting<JsonElement>("jobs").EnumerateArray()
                .Select(job => job.GetProperty("Id").GetString()).SequenceEqual(["keep-job"]) &&
            store.ReadSetting<string>("job-candidates:remove-with-book") is null,
            "book deletion clears related tasks and their candidates");
        store.DeleteTasks(new HashSet<string> { "keep-job" });
        Require(store.ReadSetting<JsonElement>("active-job-checkpoint").ValueKind == JsonValueKind.Undefined,
            "removed checkpoint is no longer recovered");
        Require(store.ImportBook(original).Id == first.Id && store.ReadEdition(first.Id, "zh-Hans").Count == 0,
            "the original can be safely reimported after removal");
        Console.WriteLine("Library and task deletion passed: scope, preserved external files, job cleanup and reimport.");

        BookDocument Import(string name)
        {
            var source = Path.Combine(path, name + ".epub");
            StorageChecks.MakeBook(source);
            using (var zip = ZipFile.Open(source, ZipArchiveMode.Update)) zip.CreateEntry(name + ".txt");
            return store.ImportBook(source);
        }
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidOperationException("Deletion check failed: " + detail);
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("verso-selection-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
