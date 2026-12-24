using System.Collections.Immutable;
using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Services;

/// <summary>Keyed features are indexed by feature type and ordinal string key.</summary>
public static class KeyedFeatureCollectionExtensions
{
    extension(IFeatureCollection features)
    {
        public void AddKeyed<T>(string key, T item) where T : class
        {
            if (!features.TryAddKeyed(key, item))
            {
                throw new ArgumentException($"A feature of type '{typeof(T)}' already uses key '{key}'.", nameof(key));
            }
        }

        public bool TryAddKeyed<T>(string key, T item) where T : class
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(item);
            var entries = features.Get<KeyedEntries<T>>() ?? new KeyedEntries<T>();
            if (entries.Items.ContainsKey(key))
            {
                return false;
            }

            features.Set(new KeyedEntries<T>(entries.Items.Add(key, (entries.NextIndex, item)), entries.NextIndex + 1));
            return true;
        }

        public bool RemoveKeyed<T>(string key) where T : class
        {
            ArgumentNullException.ThrowIfNull(key);
            var entries = features.Get<KeyedEntries<T>>();
            if (entries is null || !entries.Items.ContainsKey(key))
            {
                return false;
            }

            features.Set(entries with { Items = entries.Items.Remove(key) });
            return true;
        }

        /// <summary>Adds or replaces an entry without moving an existing key in the insertion order.</summary>
        public void SetKeyed<T>(string key, T item) where T : class
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(item);
            var entries = features.Get<KeyedEntries<T>>();
            if (entries is not null && entries.Items.TryGetValue(key, out var entry))
            {
                features.Set(entries with { Items = entries.Items.Remove(key).Add(key, (entry.Index, item)) });
            }
            else
            {
                features.AddKeyed(key, item);
            }
        }

        public T? GetKeyed<T>(string key) where T : class
        {
            ArgumentNullException.ThrowIfNull(key);
            return features.Get<KeyedEntries<T>>()?.Items.TryGetValue(key, out var entry) == true ? entry.Item : null;
        }

        /// <summary>Returns a snapshot of the keyed entries of this type in insertion order.</summary>
        public IReadOnlyList<T> GetAll<T>() where T : class =>
            features.Get<KeyedEntries<T>>()?.Items.Values.OrderBy(entry => entry.Index).Select(entry => entry.Item).ToArray() ?? [];
    }

    // Replacing the slot preserves the collection's revision and any snapshots or defaults that share its old value.
    private sealed record KeyedEntries<T>(ImmutableDictionary<string, (long Index, T Item)> Items, long NextIndex)
        where T : class
    {
        public KeyedEntries() : this(ImmutableDictionary.Create<string, (long, T)>(StringComparer.Ordinal), 0) { }
    }
}
