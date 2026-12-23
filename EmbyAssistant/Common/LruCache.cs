using System;
using System.Collections.Generic;
using System.Threading;

namespace EmbyAssistant.Common
{
    public class LruCache
    {
        private readonly int _capacity;
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, object>>> _cacheMap;
        private readonly LinkedList<KeyValuePair<string, object>> _orderList;
        private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim();

        public LruCache(int capacity = 64)
        {
            _capacity = Math.Max(1, capacity);
            _cacheMap = new Dictionary<string, LinkedListNode<KeyValuePair<string, object>>>(_capacity,
                StringComparer.OrdinalIgnoreCase);
            _orderList = new LinkedList<KeyValuePair<string, object>>();
        }

        public void AddOrUpdateCache<T>(string key, T value)
        {
            if (string.IsNullOrEmpty(key)) return;

            _lock.EnterWriteLock();
            try
            {
                if (_cacheMap.TryGetValue(key, out var existing))
                {
                    _orderList.Remove(existing);
                }
                else if (_cacheMap.Count >= _capacity && _orderList.Last != null)
                {
                    var leastUsed = _orderList.Last;
                    _orderList.RemoveLast();
                    _cacheMap.Remove(leastUsed.Value.Key);
                }

                var node = new LinkedListNode<KeyValuePair<string, object>>(new KeyValuePair<string, object>(key, value));
                _orderList.AddFirst(node);
                _cacheMap[key] = node;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        public bool TryGetFromCache<T>(string key, out T value) where T : class
        {
            value = default;
            if (string.IsNullOrEmpty(key)) return false;

            _lock.EnterWriteLock();
            try
            {
                if (_cacheMap.TryGetValue(key, out var node))
                {
                    _orderList.Remove(node);
                    _orderList.AddFirst(node);
                    value = node.Value.Value as T;
                    return value != null;
                }

                return false;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        public void Clear()
        {
            _lock.EnterWriteLock();
            try
            {
                _cacheMap.Clear();
                _orderList.Clear();
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }
    }
}
