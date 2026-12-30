using System.Collections.ObjectModel;
using System.ComponentModel;

namespace LabManager.App.ViewModels;

/// <summary>
/// Raises change notifications for every binding when its source is replaced. A row also overrides ToString: that
/// is what a screen reader says for it in a list.
/// </summary>
public abstract class ObservableItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>An empty name tells x:Bind to re-read every property.</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class ListSync
{
    /// <summary>
    /// Makes a list on screen show new data and keeps the rows that stay, so the selection, open rows and the
    /// scroll position survive a refresh.
    /// </summary>
    public static void Sync<TItem, TData>(
        this ObservableCollection<TItem> items, IReadOnlyList<TData> data,
        Func<TItem, TData, bool> isSame, Func<TData, TItem> create, Action<TItem, TData> update)
    {
        for (var i = items.Count - 1; i >= 0; i--)
            if (!data.Any(d => isSame(items[i], d))) items.RemoveAt(i);

        for (var i = 0; i < data.Count; i++)
        {
            var at = i;
            while (at < items.Count && !isSame(items[at], data[i])) at++;

            if (at == items.Count)
            {
                items.Insert(i, create(data[i]));
                continue;
            }

            if (at != i) items.Move(at, i);
            update(items[i], data[i]);
        }

        // Rows that isSame cannot tell apart.
        while (items.Count > data.Count) items.RemoveAt(items.Count - 1);
    }
}
