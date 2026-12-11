using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Crystalfly.App.ViewModels;

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that supports replacing all items with a single
/// <see cref="NotifyCollectionChangedAction.Reset"/> notification instead of one notification per item.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetChanged = new(NotifyCollectionChangedAction.Reset);

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        IReadOnlyList<T> snapshot = items switch
        {
            _ when ReferenceEquals(items, this) => [.. this],
            IReadOnlyList<T> list => list,
            _ => [.. items]
        };

        if (Count == 0 && snapshot.Count == 0)
        {
            return;
        }

        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> backing && backing.Capacity < snapshot.Count)
        {
            backing.Capacity = snapshot.Count;
        }
        for (var i = 0; i < snapshot.Count; i++)
        {
            Items.Add(snapshot[i]);
        }

        OnPropertyChanged(CountChanged);
        OnPropertyChanged(IndexerChanged);
        OnCollectionChanged(ResetChanged);
    }
}

internal static class BatchObservableCollectionExtensions
{
    public static void ReplaceAll<T>(this ObservableCollection<T> collection, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(items);
        if (collection is BatchObservableCollection<T> batch)
        {
            batch.ReplaceAll(items);
            return;
        }

        IReadOnlyList<T> snapshot = items switch
        {
            _ when ReferenceEquals(items, collection) => [.. collection],
            IReadOnlyList<T> list => list,
            _ => [.. items]
        };
        collection.Clear();
        for (var i = 0; i < snapshot.Count; i++)
        {
            collection.Add(snapshot[i]);
        }
    }
}
