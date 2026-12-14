using System.Text.Json;

namespace Verso.Core;

public sealed partial class LocalStore
{
    private const string MaterialFile = "Verso-Materials.db";
    private const int MirrorApplicationId = 0x56524D53;
    private const string MaterialFolder = "Materials";
    public string MaterialDirectory => Path.Combine(DataDirectory, MaterialFolder);

    // The workspace database is authoritative, including for installations with an offline legacy mirror.
    private static string InitializeMaterialLibrary(SqliteDatabase db, string folder)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, MaterialFile);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(file);
        var created = !File.Exists(file);
        db.Execute("ATTACH DATABASE ? AS shelf;", file);
        return db.Transaction(() =>
        {
            var library = ReadMaterialLibraryId(db);
            if (created) db.ExecuteScript($"PRAGMA shelf.application_id={MirrorApplicationId};");
            db.ExecuteScript("CREATE TABLE IF NOT EXISTS shelf.verso_materials(library TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(library,key));");
            db.Execute("""
                INSERT INTO shelf.verso_materials SELECT ?,key,value FROM settings WHERE key GLOB 'material:*'
                ON CONFLICT(library,key) DO UPDATE SET value=excluded.value WHERE value<>excluded.value;
                """, library);
            db.Execute("""
                DELETE FROM shelf.verso_materials WHERE library=? AND NOT EXISTS
                (SELECT 1 FROM settings s WHERE s.key=verso_materials.key AND s.key GLOB 'material:*');
                """, library);
            db.Execute("DELETE FROM settings WHERE key='material-folder';");
            return library;
        });
    }

    private static string ReadMaterialLibraryId(SqliteDatabase db)
    {
        var id = db.Query("SELECT value FROM settings WHERE key = 'material-library-id';", r => r.Text(0)).SingleOrDefault();
        if (id is not null) return id;
        id = Guid.NewGuid().ToString("N");
        db.Execute("INSERT INTO settings VALUES ('material-library-id', ?);", id);
        return id;
    }

    private string AttachMaterialLibrary(SqliteDatabase db)
    {
        var path = Path.Combine(MaterialDirectory, MaterialFile);
        if (!File.Exists(path)) return InitializeMaterialLibrary(db, MaterialDirectory);
        db.Execute("ATTACH DATABASE ? AS shelf;", path);
        return ReadMaterialLibraryId(db);
    }

    private static void WriteMaterial(SqliteDatabase db, string library, string key, string json)
    {
        db.Execute("INSERT OR REPLACE INTO settings VALUES (?,?);", key, json);
        db.Execute("INSERT OR REPLACE INTO shelf.verso_materials VALUES (?,?,?);", library, key, json);
    }

    public IReadOnlyList<SavedParagraph> SaveBookMaterial<T>(BookDocument book, string language, T material,
        GlossaryRevision? revision = null)
    {
        EpubService.ValidateLanguage(language);
        using var db = Open();
        var library = AttachMaterialLibrary(db);
        return db.Transaction(() =>
        {
            var updated = new List<SavedParagraph>();
            if (revision is not null)
            {
                var paragraphs = book.Chapters.SelectMany(ch => ch.Paragraphs).ToDictionary(p => p.Id);
                var rows = db.Query("SELECT paragraph_id,text_runs,reviewed,origin,saved_at FROM translations WHERE book_id=? AND language=?;",
                    ReadSaved, book.Id, language);
                foreach (var saved in rows)
                    if (paragraphs.TryGetValue(saved.ParagraphId, out var p) && revision.Apply(p, saved) is { } next &&
                        WriteRevision(db, book.Id, language, next, protectReviewed: false, onlyIfAbsent: false)) updated.Add(next);
            }
            WriteMaterial(db, library, $"material:{book.Id}:{language.ToLowerInvariant()}", JsonSerializer.Serialize(material, StoredJson));
            return updated;
        });
    }
}
