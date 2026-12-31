using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using LabManager.Core.Cleanup;
using LabManager.Core.Plans;

namespace LabManager.HyperV.Folders;

/// <summary>
/// The lab store. A definition decides what runs on this computer as administrator, so it is not enough that nobody else gets
/// a right on it: whoever has a file open can go on changing it, and whoever has a folder open can go on changing its rights.
/// So copies take the place of what somebody else could change, in new files and new folders. Nobody has these open.
/// </summary>
public sealed partial class FolderTree
{
    /// <summary>Everything in the store but labs of other people.</summary>
    /// <param name="open">Gets what stays as it was, because another program has it open.</param>
    private void ProtectStore(string store, RawSecurityDescriptor rights, List<string> open, CancellationToken cancellationToken)
    {
        var labs = Path.Combine(store, Labs);
        foreach (var found in Directory.GetFileSystemEntries(store))
        {
            if (!found.Equals(labs, StringComparison.OrdinalIgnoreCase)) Secure(found, rights, store, open, cancellationToken);
        }

        if (!Directory.Exists(labs)) return;
        using var folder = FolderItem.Open(labs, toChange: true);
        if (folder.IsLink) return; // the check afterwards says so

        // The app watches this one, so it stays where it is.
        var now = folder.Rights;
        var next = _rules.Clean(now, rights, isDirectory: true);
        if (!TakeControl(folder, now, next, open)) return;

        foreach (var lab in Directory.GetFileSystemEntries(labs))
        {
            if (!HasOfOthers(lab)) Secure(lab, next ?? now, store, open, cancellationToken);
        }
    }

    /// <param name="folder">The rights of the folder it is in.</param>
    private void Secure(string path, RawSecurityDescriptor folder, string store, List<string> open, CancellationToken cancellationToken)
    {
        if (FindOpenItem(path) is not null)
        {
            Renew(path, store, content: null, cancellationToken);
            return;
        }

        using var item = FolderItem.Open(path, toChange: true);
        var now = item.Rights;
        var next = _rules.Clean(now, folder, item.IsDirectory);
        if (next is not null) item.Set(next);
        if (item.IsDirectory) CleanBelow(item.Path, next ?? now, DisksIn(item.Path, []), open, cancellationToken);
    }

    /// <summary>
    /// Whether something in a lab is of other people, or does not tell whose it is, like a link. Then the lab stays as it is.
    /// </summary>
    private bool HasOfOthers(string lab)
    {
        var items = new Stack<string>([lab]);
        while (items.TryPop(out var next))
        {
            try
            {
                using var item = FolderItem.Open(next, toChange: false);
                if (item.IsLink || _rules.FindOtherOn(item.Rights, except: _own) is not null) return true;
                foreach (var found in item.IsDirectory ? Directory.GetFileSystemEntries(next) : []) items.Push(found);
            }
            catch (Win32Exception ex) when (FolderItem.IsGone(ex)) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException) { return true; }
        }

        return false;
    }

    /// <summary>Gives administrators one lab of somebody else, or what somebody else has in a lab.</summary>
    /// <param name="path">The folder of the lab.</param>
    /// <param name="content">What was in it when the user agreed, see <see cref="Fingerprint"/>. Null takes what is there.</param>
    /// <exception cref="PlanOutOfDateException">Something else is in it now.</exception>
    /// <exception cref="InvalidOperationException">Another program has something in it open, or the store itself is not protected.</exception>
    public void TakeOver(string path, string? content = null, CancellationToken cancellationToken = default)
    {
        var labs = Path.GetDirectoryName(path)!;
        var store = Path.GetDirectoryName(labs)!;
        if ((FindOpenItem(store, isAlone: true) ?? FindOpenItem(labs, isAlone: true)) is { } problem)
            throw new InvalidOperationException($"{problem} So somebody could change the lab again. Protect the lab definitions first.");

        using var privileges = new FilePrivileges();
        Renew(path, store, content, cancellationToken);
    }

    /// <summary>
    /// The names and the content of all files in a folder, as one short text. It is the same only when nothing was changed,
    /// added or removed. What is behind a link does not count.
    /// </summary>
    /// <exception cref="Win32Exception">Something in it cannot be read.</exception>
    public static string Fingerprint(string path)
    {
        using var privileges = new FilePrivileges();
        var files = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var folders = new Stack<string>([path]);
        while (folders.TryPop(out var folder))
        {
            foreach (var found in Directory.GetFileSystemEntries(folder))
            {
                using var item = FolderItem.OpenToRead(found);
                if (item.IsDirectory && !item.IsLink) { folders.Push(found); continue; }

                using var content = item.IsLink ? Stream.Null : item.Content;
                files.Add(Path.GetRelativePath(path, found), SHA256.HashData(content));
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(f => $"{f.Key.ToUpperInvariant()} {Convert.ToHexString(f.Value)}")))));
    }

    /// <summary>Puts a copy in the place of a file or folder.</summary>
    /// <param name="store">Where the copy is made. Only administrators can change it.</param>
    private void Renew(string path, string store, string? content, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var (copy, old) = (Path.Combine(store, $"new-{id}"), Path.Combine(store, $"old-{id}"));
        try
        {
            Copy(path, copy, cancellationToken);
            if (content is not null && Fingerprint(copy) != content)
                throw new PlanOutOfDateException($"Since the review, something in '{path}' was changed. Look at it, and review it again.");

            Move(path, old);
            try { Move(copy, path); }
            catch { Move(old, path); throw; }
        }
        catch
        {
            try { Delete(copy, store); } catch (IOException) { /* only administrators can read it */ }
            throw;
        }

        Delete(old, store);
    }

    private void Copy(string from, string to, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var item = FolderItem.OpenToRead(from);
            if (item.IsLink) throw new InvalidOperationException($"'{from}' is a link to another place, so nothing was changed. Remove the link first.");
            if (item.IsDirectory)
            {
                Create(to);
                foreach (var found in Directory.GetFileSystemEntries(from)) Copy(found, Path.Combine(to, Path.GetFileName(found)), cancellationToken);
                return;
            }

            var changed = File.GetLastWriteTimeUtc(from);
            var rights = new FileSecurity();
            rights.SetSecurityDescriptorSddlForm(_rules.NewFile);
            using (var content = item.Content)
            using (var target = new FileInfo(to).Create(FileMode.CreateNew, FileSystemRights.WriteData | FileSystemRights.AppendData, FileShare.None, 81920, FileOptions.None, rights))
                content.CopyTo(target);
            File.SetLastWriteTimeUtc(to, changed);
        }
        catch (Win32Exception ex) when (FolderItem.IsInUse(ex)) { throw IsOpen(from, ex); }
    }

    /// <summary>Windows moves no folder in which something is open.</summary>
    private static void Move(string from, string to)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                if (Directory.Exists(from)) Directory.Move(from, to);
                else File.Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The app reads the definitions for a moment when it notices a change.
                if (tries == 5) throw IsOpen(from, ex);
                Thread.Sleep(300);
            }
        }
    }

    private static InvalidOperationException IsOpen(string path, Exception reason) => new(
        $"'{path}' is open in another program, which could still change it. So it stays as it is, and no job uses it. Close that program, or restart this computer. Then try again. ({reason.Message.Trim()})", reason);

    private static void Delete(string path, string store)
    {
        if (Directory.Exists(path)) SafeDelete.DeleteTree(path, store);
        else SafeDelete.DeleteFile(path, store);
    }
}