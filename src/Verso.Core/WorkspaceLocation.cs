using System.Text.Json;

namespace Verso.Core;

// The launcher keeps only routing information and per-user credentials at the stable root.
public sealed class WorkspaceLocation(string root)
{
    private sealed record Route(string Active, string? Pending = null, bool Cleanup = false, string? Identity = null);
    private readonly string home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private string Config => Path.Combine(home, "workspace.json");
    private Route Read()
    {
        try
        {
            var route = JsonSerializer.Deserialize<Route>(File.ReadAllText(Config));
            if (route is null || !Path.IsPathFullyQualified(route.Active)) throw new InvalidDataException(Config);
            return route;
        }
        catch (FileNotFoundException) { return new(home); }
        catch (DirectoryNotFoundException) when (!Directory.Exists(home)) { return new(home); }
    }

    private void Write(Route route)
    {
        var temp = Config + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(output, route);
                output.Flush(true);
            }
            File.Move(temp, Config, true);
        }
        finally { File.Delete(temp); }
    }

    public string Current
    {
        get
        {
            var route = Read();
            var path = route.Active;
            var marker = Path.Combine(path, ".verso-workspace");
            if (File.Exists(Config) && (!File.Exists(Path.Combine(path, "verso.db")) ||
                route.Identity != null && (!File.Exists(marker) || File.ReadAllText(marker) != route.Identity)))
                throw new IOException($"工作区不可用，请重新连接磁盘后打开 Verso。\n{path}");
            return path;
        }
    }
    public string? Pending => Read().Pending;
    public void Cancel() => Write(Read() with { Pending = null, Cleanup = false });

    public void Schedule(string parent, bool cleanup)
    {
        var source = Current;
        var target = Path.Combine(Path.GetFullPath(parent), "Verso-Data");
        Validate(source, target);
        Write(Read() with { Pending = target, Cleanup = cleanup });
    }

    private static void Validate(string source, string target)
    {
        if (target.StartsWith(@"\\") || new DriveInfo(Path.GetPathRoot(target)!).DriveType == DriveType.Network)
            throw new IOException("请选择本地磁盘。");
        if (Directory.Exists(target) || File.Exists(target) ||
            target.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"请在当前工作区之外选择不含 Verso-Data 的文件夹。\n{target}");
    }

    // Called once after the instance mutex is acquired, before any queue, window or provider opens.
    public string? ApplyPending()
    {
        var route = Read();
        if (route.Pending is not { } target) return null;
        var source = Current;
        var stage = target + ".partial-" + Guid.NewGuid().ToString("N");
        var oldFiles = new List<string>();
        try
        {
            Validate(source, target);
            if (!Directory.Exists(Path.GetDirectoryName(target))) throw new DirectoryNotFoundException(target);
            Directory.CreateDirectory(Path.Combine(stage, "books"));
            LocalStore.CopyWorkspace(source, stage, target, oldFiles);
            var identity = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(stage, ".verso-workspace"), identity);
            Directory.Move(stage, target);
            Write(new(target, Identity: identity));
        }
        catch (Exception error)
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return $"迁移未完成，继续使用原工作区。请在设置中更换位置或取消迁移。\n{error.Message}";
        }
        if (route.Cleanup)
        {
            try
            {
                foreach (var path in oldFiles) File.Delete(path);
            }
            catch (Exception error) { return $"已迁移，部分旧副本未能清理。\n{error.Message}"; }
        }
        return null;
    }
}

public sealed partial class LocalStore
{
    internal static void CopyWorkspace(string source, string stage, string target, List<string> oldFiles)
    {
        var original = Path.Combine(source, "verso.db");
        var copy = Path.Combine(stage, "verso.db");
        if (!File.Exists(original) || File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(original);
        using var db = new SqliteDatabase(original);
        if (db.Query("PRAGMA wal_checkpoint(TRUNCATE);", r => r.Integer(0)).Single() != 0)
            throw new IOException("工作区正在使用，请先关闭其他实例。");
        db.Transaction(() =>
        {
            File.Copy(original, copy);
            using var destination = new SqliteDatabase(copy);
            var books = db.Query("SELECT id, source_path, original_path FROM books;",
                r => (Id: r.Text(0)!, Path: r.Text(1)!, Original: r.Text(2)!));
            var originals = books.Select(b => b.Original).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folder = Path.Combine(source, "books");
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(folder);
            destination.Transaction(() =>
            {
                foreach (var book in books)
                {
                    var name = book.Id + ".epub";
                    var path = Path.Combine(folder, name);
                    if (book.Id.Length != 64 || !book.Id.All(Uri.IsHexDigit) ||
                        !path.Equals(book.Path, StringComparison.OrdinalIgnoreCase) ||
                        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(book.Path);
                    var snapshot = Path.Combine(stage, "books", name);
                    File.Copy(path, snapshot);
                    if (!MatchesSnapshot(snapshot, book.Id)) throw new InvalidDataException(path);
                    destination.Execute("UPDATE books SET source_path=? WHERE id=?;", Path.Combine(target, "books", name), book.Id);
                    if (!originals.Contains(path)) oldFiles.Add(path);
                }
                return true;
            });
            var library = InitializeMaterialLibrary(destination, Path.Combine(stage, MaterialFolder));
            if (destination.Query("PRAGMA shelf.integrity_check;", r => r.Text(0)) is not ["ok"])
                throw new InvalidDataException(MaterialFile);
            var mirror = Path.Combine(source, MaterialFolder, MaterialFile);
            if (File.Exists(mirror) && !File.GetAttributes(Path.GetDirectoryName(mirror)!).HasFlag(FileAttributes.ReparsePoint)
                && !File.GetAttributes(mirror).HasFlag(FileAttributes.ReparsePoint) &&
                db.Query("SELECT 1 FROM settings WHERE key='material-folder';", _ => true).Count == 0)
            {
                using var previous = new SqliteDatabase(mirror);
                if (previous.Query("PRAGMA application_id;", r => r.Integer(0)).Single() == MirrorApplicationId &&
                    previous.Query("SELECT 1 FROM verso_materials WHERE library<>? LIMIT 1;", _ => true, library).Count == 0)
                    oldFiles.Add(mirror);
            }
            if (destination.Query("PRAGMA integrity_check;", r => r.Text(0)) is not ["ok"] ||
                destination.Query("PRAGMA foreign_key_check;", _ => true).Count != 0)
                throw new InvalidDataException(copy);
            oldFiles.Insert(0, original);
            return true;
        });
    }
}
