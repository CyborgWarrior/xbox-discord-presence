using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Generic bounded LRU cache used for frozen decoded WPF bitmaps so active images
    /// (gamerpic, console badge, current cover art) are never cliff-evicted.
    /// </summary>
    public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
    {
        private readonly int _capacity;
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
        private readonly LinkedList<(TKey Key, TValue Value)> _lruList = new();
        private readonly object _lock = new();

        public BoundedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

            _capacity = capacity;
            _map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(capacity, comparer);
        }

        public int Count
        {
            get { lock (_lock) return _map.Count; }
        }

        public bool TryGetValue(TKey key, out TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _lruList.Remove(node);
                    _lruList.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }

                value = default!;
                return false;
            }
        }

        public void Set(TKey key, TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    _lruList.Remove(existing);
                    existing.Value = (key, value);
                    _lruList.AddFirst(existing);
                    return;
                }

                if (_map.Count >= _capacity && _lruList.Last != null)
                {
                    var oldest = _lruList.Last;
                    _lruList.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                var node = new LinkedListNode<(TKey, TValue)>((key, value));
                _lruList.AddFirst(node);
                _map[key] = node;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _lruList.Clear();
            }
        }
    }

    /// <summary>
    /// Downloads and decodes remote artwork off the UI thread at exact display resolution with
    /// strict HTTP/HTTPS validation, byte-size caps, frozen BitmapImage instances, and bounded LRU eviction.
    /// </summary>
    public sealed class ImageCacheService
    {
        private readonly HttpClient _http;
        private readonly BoundedLruCache<string, BitmapImage> _cache;

        public ImageCacheService(int maxEntries = 24, HttpClient? httpClient = null)
        {
            _http = httpClient ?? SharedHttp.Client;
            _cache = new BoundedLruCache<string, BitmapImage>(maxEntries, StringComparer.OrdinalIgnoreCase);
        }

        public async Task<BitmapImage?> GetOrDownloadAsync(string? url, int decodePixelWidth, CancellationToken cancellationToken = default)
        {
            if (!SharedHttp.IsHttpOrHttpsUri(url, out var parsed) || parsed == null)
                return null;

            string normalizedUrl = parsed.AbsoluteUri;
            string cacheKey = $"{decodePixelWidth}|{normalizedUrl}";

            if (_cache.TryGetValue(cacheKey, out var cached))
                return cached;

            try
            {
                byte[] bytes = await SharedHttp.GetBytesWithLimitAsync(
                    _http,
                    normalizedUrl,
                    SharedHttp.MaxImageBytes,
                    SharedHttp.ImageTimeout,
                    cancellationToken).ConfigureAwait(false);

                BitmapImage bmp = await Task.Run(() =>
                {
                    using var ms = new MemoryStream(bytes);
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.DecodePixelWidth = decodePixelWidth;
                    img.StreamSource = ms;
                    img.EndInit();
                    img.Freeze();
                    return img;
                }, cancellationToken).ConfigureAwait(false);

                _cache.Set(cacheKey, bmp);
                return bmp;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ImageCacheService] Download/decode warning ({normalizedUrl}): {ex.Message}");
                return null;
            }
        }

        public void Clear() => _cache.Clear();
    }
}
