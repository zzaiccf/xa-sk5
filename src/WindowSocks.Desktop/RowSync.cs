using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
namespace WindowSocks.Desktop;

public static class RowSync
{
    // Replaces only rows whose key or visible content changed. Re-assigning ItemsSource on
    // every refresh reset column sorting, scroll position and keyboard focus every 5 seconds.
    public static void Sync<T>(ObservableCollection<T> items, IReadOnlyList<T> source, Func<T, string> key, Func<T, string> signature)
    {
        var wanted = source.Select(key).ToHashSet(StringComparer.Ordinal);
        for (int i = items.Count - 1; i >= 0; i--) if (!wanted.Contains(key(items[i]))) items.RemoveAt(i);
        for (int i = 0; i < source.Count; i++) {
            var item = source[i]; string k = key(item);
            int at = -1;
            for (int j = i; j < items.Count; j++) if (key(items[j]) == k) { at = j; break; }
            if (at < 0) { items.Insert(i, item); continue; }
            if (at != i) items.Move(at, i);
            if (signature(items[i]) != signature(item)) items[i] = item;
        }
        while (items.Count > source.Count) items.RemoveAt(items.Count - 1);
    }
}
