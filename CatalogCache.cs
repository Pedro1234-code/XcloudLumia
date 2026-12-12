using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.UI.Xaml.Media.Imaging;

namespace GreenVitaUwp
{
    internal static class CatalogCache
    {
        private static readonly SemaphoreSlim Slots = new SemaphoreSlim(4);
        private static readonly HttpClient Client = new HttpClient
        {
            MaxResponseContentBufferSize = 3 * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(12)
        };
        private static string Root => ApplicationData.Current.LocalCacheFolder.Path;
        private static int writes;
        // Accessed only from the XAML dispatcher. Share bytes across decode sizes.
        private static readonly Dictionary<Uri, Task<byte[]>> Pending = new Dictionary<Uri, Task<byte[]>>();

        public static BitmapImage Image(Uri uri, int height)
        {
            if (uri == null) return null;
            var image = new BitmapImage();
            if (height == 0) image.DecodePixelWidth = 960;
            else image.DecodePixelHeight = height;
            _ = LoadAsync(uri, image);
            return image;
        }

        private static async Task LoadAsync(Uri uri, BitmapImage image)
        {
            string path = null;
            bool owner = false;
            try
            {
                var key = CryptographicBuffer.ConvertStringToBinary(uri.AbsoluteUri, BinaryStringEncoding.Utf8);
                var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).HashData(key);
                var folder = Path.Combine(Root, "catalog-art");
                path = Path.Combine(folder, CryptographicBuffer.EncodeToHexString(hash));
                if (!Pending.TryGetValue(uri, out var request))
                {
                    request = ReadAsync(uri, folder, path);
                    Pending.Add(uri, request);
                    owner = true;
                }
                var bytes = await request;
                using (var stream = new MemoryStream(bytes).AsRandomAccessStream())
                    await image.SetSourceAsync(stream);
            }
            catch (Exception)
            {
                if (owner && path != null)
                    await Task.Run(() => { try { File.Delete(path); } catch (Exception) { } });
                image.UriSource = uri;
            }
            finally
            {
                if (owner) Pending.Remove(uri);
            }
        }

        private static Task<byte[]> ReadAsync(Uri uri, string folder, string path)
        {
            return Task.Run(async () =>
                {
                    await Slots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-14))
                            return File.ReadAllBytes(path);
                        var data = await Client.GetByteArrayAsync(uri).ConfigureAwait(false);
                        try
                        {
                            Directory.CreateDirectory(folder);
                            File.WriteAllBytes(path, data);
                            if ((Interlocked.Increment(ref writes) - 1) % 32 == 0) Trim(folder);
                        }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
                        return data;
                    }
                    finally { Slots.Release(); }
                });
        }

        private static void Trim(string folder)
        {
            var files = new DirectoryInfo(folder).GetFiles();
            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            long size = 0;
            foreach (var file in files)
                if ((size += file.Length) > 64L * 1024 * 1024) file.Delete();
        }

        private static Uri ReadUri(BinaryReader reader)
        {
            return Uri.TryCreate(reader.ReadString(), UriKind.Absolute, out var uri) && uri.Scheme == "https" ? uri : null;
        }

        public static List<string> Missing(Dictionary<string, List<GameItem>> products, string locale)
        {
            var missing = new HashSet<string>(products.Keys, StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var reader = new BinaryReader(File.OpenRead(Path.Combine(Root, "catalog-v1.bin"))))
                {
                    if (reader.ReadString() != locale) return new List<string>(missing);
                    int count = reader.ReadInt32();
                    long cutoff = DateTime.UtcNow.AddDays(-1).Ticks;
                    for (int i = 0; i < count; i++)
                    {
                        var id = reader.ReadString();
                        long saved = reader.ReadInt64();
                        var title = reader.ReadString();
                        var description = reader.ReadString();
                        var publisher = reader.ReadString();
                        var cover = ReadUri(reader);
                        var banner = ReadUri(reader);
                        var square = ReadUri(reader);
                        if (saved < cutoff || cover == null || banner == null || !missing.Remove(id)) continue;
                        foreach (var game in products[id])
                        {
                            game.Title = title;
                            game.Description = description;
                            game.Publisher = publisher;
                            game.CoverUri = cover;
                            game.BannerUri = banner;
                            game.SquareArtUri = square;
                            game.CachedAt = saved;
                        }
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            return new List<string>(missing);
        }

        public static void Save(Dictionary<string, List<GameItem>> products, string locale)
        {
            try
            {
                using (var writer = new BinaryWriter(File.Create(Path.Combine(Root, "catalog-v1.bin"))))
                {
                    writer.Write(locale);
                    writer.Write(products.Count);
                    var now = DateTime.UtcNow.Ticks;
                    foreach (var pair in products)
                    {
                        var game = pair.Value[0];
                        writer.Write(pair.Key);
                        writer.Write(game.CachedAt == 0 ? now : game.CachedAt);
                        writer.Write(game.Title ?? "");
                        writer.Write(game.Description ?? "");
                        writer.Write(game.Publisher ?? "");
                        writer.Write(game.CoverUri?.AbsoluteUri ?? "");
                        writer.Write(game.BannerUri?.AbsoluteUri ?? "");
                        writer.Write(game.SquareArtUri?.AbsoluteUri ?? "");
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }
}
