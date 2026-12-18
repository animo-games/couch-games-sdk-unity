using System.Collections;
using System.Collections.Generic;

namespace Animo.CouchGames.Net
{
    /// <summary>
    /// A map that iterates in insertion order, as a JavaScript Map does; a key
    /// set again keeps its place, one removed and added again goes last. The
    /// connection layer's events come out in this order, and every SDK runs the
    /// same scenarios, so the order is part of the behaviour.
    /// </summary>
    internal sealed class OrderedMap<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>
    {
        private readonly Dictionary<TKey, TValue> values = new Dictionary<TKey, TValue>();
        private readonly List<TKey> order = new List<TKey>();

        public int Count => order.Count;

        public TValue this[TKey key]
        {
            get => values[key];
            set
            {
                if (!values.ContainsKey(key)) order.Add(key);
                values[key] = value;
            }
        }

        public bool ContainsKey(TKey key) => values.ContainsKey(key);
        public bool TryGetValue(TKey key, out TValue value) => values.TryGetValue(key, out value);

        public bool Remove(TKey key)
        {
            if (!values.Remove(key)) return false;
            order.Remove(key);
            return true;
        }

        public void Clear()
        {
            values.Clear();
            order.Clear();
        }

        /// <summary>The keys, in order, as a copy safe to change the map under.</summary>
        public List<TKey> KeyList() => new List<TKey>(order);

        /// <summary>The pairs, in order, as a copy safe to change the map under.</summary>
        public List<KeyValuePair<TKey, TValue>> PairList()
        {
            var list = new List<KeyValuePair<TKey, TValue>>(order.Count);
            foreach (var key in order) list.Add(new KeyValuePair<TKey, TValue>(key, values[key]));
            return list;
        }

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => PairList().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A set that iterates in insertion order, as a JavaScript Set does.</summary>
    internal sealed class OrderedSet<T> : IEnumerable<T>
    {
        private readonly HashSet<T> members = new HashSet<T>();
        private readonly List<T> order = new List<T>();

        public OrderedSet() { }

        public OrderedSet(IEnumerable<T> items)
        {
            foreach (var item in items) Add(item);
        }

        public int Count => order.Count;
        public bool Contains(T item) => members.Contains(item);

        public bool Add(T item)
        {
            if (!members.Add(item)) return false;
            order.Add(item);
            return true;
        }

        public bool Remove(T item)
        {
            if (!members.Remove(item)) return false;
            order.Remove(item);
            return true;
        }

        public void Clear()
        {
            members.Clear();
            order.Clear();
        }

        public T First() => order[0];

        /// <summary>The members, in order, as a copy safe to change the set under.</summary>
        public List<T> ToList() => new List<T>(order);

        public IEnumerator<T> GetEnumerator() => ToList().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
