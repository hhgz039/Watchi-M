using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace WatchiM.Models;

/// <summary>
/// ObservableCollection with single-Reset ReplaceAll to avoid N individual UI layout notifications.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        CheckReentrancy();
        int initialCount = Items.Count;
        foreach (T item in items)
        {
            Items.Add(item);
        }

        if (Items.Count == initialCount)
            return;

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (T item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
