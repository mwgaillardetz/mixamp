using System.Security.Cryptography;
using System.Text.Json;

namespace Mixamp.Core;

// Neither rolling back the source nor dropping the move journal is safe in this state.
public sealed class UnverifiedMoveException(string message,Exception cause) : IOException(message,cause);

// Callers establish the approved path and hold their source and directory handles through Commit.
public sealed class Replacement(Store store, Scope scope, string id)
{
    record Entry(
        string Path,
        string Before,
        string After,
        string Temp,
        string Backup,
        string Change
    );

    string Key => "write/" + id;

    public void ClearVerifiedSource(string path, string digest)
    {
        var saved = store.Get(scope.Key, Key);
        if (string.IsNullOrEmpty(saved)) return;
        var entry = JsonSerializer.Deserialize<Entry>(saved)!;
        if (entry.Path == path && (entry.Before == digest || entry.After == digest))
            store.Set(scope.Key, Key, "");
    }

    public static string Digest(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    // File.Exists also returns false for access errors and disconnected shares.
    public static bool Missing(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
    }

    static bool Matches(string path,string expected) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
        Digest(path) == expected;

    public static void MoveVerified(string source,string target,string expected,Action<string,string>? move=null)
    {
        // A lost SMB reply is not a reason to repeat a rename. Check the actual
        // outcome through a fresh handle, even when the rename returned success.
        Exception? failure=null;
        try { (move ?? File.Move)(source,target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure=ex; }
        try
        {
            if (!Missing(target))
            {
                if (!Matches(target,expected)) throw new IOException("The destination doesn’t match the verified file.");
                if (!Missing(source)) throw new IOException("The old path is still occupied.");
                return;
            }
            if (!Matches(source,expected)) throw new IOException("The source file changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnverifiedMoveException($"Couldn’t verify the move from {source} to {target}. {ex.Message} "+
                "Check both paths before retrying. The change history was kept.",ex);
        }
        // Only the verified original remains. The caller can safely undo its tag edit.
        throw new IOException($"The file was not moved to {target}. "+failure?.Message,failure);
    }

    public static void VerifyReplacement(string path,string after,string backup,string before)
    {
        try
        {
            if (Matches(path,after) && Matches(backup,before)) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Couldn’t verify the file and backup. Check {path} and {backup}.",ex);
        }
        throw new IOException($"File or backup contents did not match. Check {path} and {backup}.");
    }

    public string? Reconcile(string path, string change)
    {
        var value = store.Get(scope.Key, Key);
        if (string.IsNullOrEmpty(value))
            return null;
        var entry = JsonSerializer.Deserialize<Entry>(value)!;
        if (entry.Path != path)
            throw new IOException(
                "Mapping changed after a replacement. Review the backup at " + entry.Backup
            );
        string current = Digest(path);
        if (current == entry.After && entry.Change == change)
        {
            if (!Matches(entry.Backup,entry.Before)) throw new IOException("The original backup changed: "+entry.Backup);
            return "Previously completed file change verified. Backup at " + entry.Backup;
        }
        if (current != entry.After && current != entry.Before)
            throw new IOException(
                "External change or incomplete replacement. Review the backup at " + entry.Backup
            );
        store.Set(scope.Key, Key, "");
        return null;
    }

    public string Commit(
        string path,
        string before,
        string temp,
        string change,
        Action<string, string, string>? replace = null,
        Action<string,string>? recordBackup = null,
        string? approvedResult = null
    )
    {
        // Ask the filesystem (including SMB) to flush the edited copy before
        // the original is replaced. A failed flush must stop the write here.
        using (var staged=File.Open(temp,FileMode.Open,FileAccess.Write,FileShare.Read))
            staged.Flush(flushToDisk:true);
        var entry = new Entry(path, before, Digest(temp), temp, temp + ".bak", change);
        if (approvedResult != null && entry.After != approvedResult)
            throw new IOException("The staged file differs from the approved preview. The original was retained.");
        if (Digest(path) != before)
            throw new IOException("Source changed during staging.");
        store.Set(scope.Key, Key, JsonSerializer.Serialize(entry));
        recordBackup?.Invoke(entry.Backup, entry.After);
        (replace ?? ((source, target, backup) => File.Replace(source, target, backup, false)))(
            temp,
            path,
            entry.Backup
        );
        VerifyReplacement(path,entry.After,entry.Backup,before);
        return "Verified file tags and encoded frames. Backup at " + entry.Backup;
    }

    public string CommitTags(Track track, string path, string before, string temp, string change, string? batch,
        ArtistRelocation? move = null, Func<string,IDisposable>? pin = null, string? approvedResult = null)
    {
        long journal = 0;
        string backup = "", after = "";
        var result = Commit(path, before, temp, change, recordBackup:(saved,digest) =>
        {
            backup = saved; after = digest;
            if (batch != null)
                journal = store.Remember(scope,batch,"Edit file tags",new(track,"Tags",track.FilePath,saved,before,digest,path));
        },approvedResult:approvedResult);
        if (move == null) return result;
        try { move.Commit(store,scope,batch!,pin,after); }
        catch (UnverifiedMoveException ex)
        {
            throw new IOException(ex.Message+" Original backup: "+backup,ex);
        }
        catch
        {
            if (Matches(path,after) && Matches(backup,before))
            {
                File.Replace(backup,path,null);
                if (!Matches(path,before)) throw new IOException("Couldn’t verify the restored original at "+path);
                store.Forget(scope,journal);
                store.Set(scope.Key,Key,"");
            }
            throw;
        }
        return "Saved file tags and moved the track to " + move.To;
    }
}
