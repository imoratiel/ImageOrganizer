using Microsoft.Extensions.Configuration;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageOrganizer.Classes
{
    public class SimilarityOptions
    {
        public bool Enabled { get; set; } = true;
        // Min visual similarity (correlation -1..1 of brightness-normalized 16x16 grey images) with the previous photo
        public double MinSimilarity { get; set; } = 0.80;
        // Min similarity with the first photo of the group (stops slow drift into a different scene)
        public double MinSimilarityToFirst { get; set; } = 0.50;
        // Photos taken at most this many seconds apart (EXIF) are a burst: grouped even if they look less alike. 0 disables
        public double BurstSeconds { get; set; } = 5;
        // If both photos have an EXIF capture date, they must be at most this far apart. 0 disables the check
        public double MaxSecondsBetweenShots { get; set; } = 300;
        public int MaxGroupSize { get; set; } = 40;

        public static SimilarityOptions FromConfiguration(IConfiguration configuration)
        {
            SimilarityOptions options = new SimilarityOptions();
            if (configuration == null)
                return options;

            IConfigurationSection section = configuration.GetSection("SimilarPhotos");
            if (bool.TryParse(section["Enabled"], out bool enabled)) options.Enabled = enabled;
            if (TryParseDouble(section["MinSimilarity"], out double minSimilarity)) options.MinSimilarity = minSimilarity;
            if (TryParseDouble(section["MinSimilarityToFirst"], out double toFirst)) options.MinSimilarityToFirst = toFirst;
            if (TryParseDouble(section["BurstSeconds"], out double burst)) options.BurstSeconds = burst;
            if (TryParseDouble(section["MaxSecondsBetweenShots"], out double seconds)) options.MaxSecondsBetweenShots = seconds;
            if (int.TryParse(section["MaxGroupSize"], out int maxGroup) && maxGroup >= 2) options.MaxGroupSize = maxGroup;
            return options;
        }

        private static bool TryParseDouble(string value, out double result)
        {
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        }
    }

    public class PhotoInfo
    {
        public string Path { get; set; }
        // 16x16 grey image normalized to mean 0 / std 1, so exposure changes don't matter
        public float[] Signature { get; set; }
        public DateTime? DateTaken { get; set; }
        public BitmapSource Thumbnail { get; set; }
        public long Length { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>
    /// Groups consecutive photos that look alike (same shot, same pose...): correlation of small brightness-normalized
    /// grey images, plus EXIF capture time to catch bursts. (A 64-bit dHash was tried first and failed on photos with
    /// large flat areas like sky/sea/sand: near-equal neighbouring cells flip bits with tiny exposure or framing changes.)
    /// Thread-safe: meant to be called from a background task.
    /// </summary>
    public class SimilarPhotoDetector
    {
        private const int ThumbnailWidth = 240;
        private static Logger logger = LogManager.GetCurrentClassLogger();

        private readonly ConcurrentDictionary<string, PhotoInfo> cache = new ConcurrentDictionary<string, PhotoInfo>(StringComparer.OrdinalIgnoreCase);

        public SimilarityOptions Options { get; }

        public SimilarPhotoDetector(SimilarityOptions options)
        {
            Options = options ?? new SimilarityOptions();
        }

        /// <summary>
        /// Returns the run of similar photos starting at pending[0] (just that photo if the next one is different,
        /// empty if it can't be read).
        /// </summary>
        public List<PhotoInfo> FindGroup(IList<string> pending, CancellationToken token)
        {
            List<PhotoInfo> group = new List<PhotoInfo>();
            if (pending == null || pending.Count == 0)
                return group;

            PhotoInfo first = GetInfo(pending[0]);
            if (first == null)
                return group;
            group.Add(first);

            PhotoInfo previous = first;
            for (int i = 1; i < pending.Count && group.Count < Options.MaxGroupSize; i++)
            {
                token.ThrowIfCancellationRequested();
                PhotoInfo current = GetInfo(pending[i]);
                if (current == null || !AreSimilar(previous, current))
                    break;
                if (!IsBurst(previous, current) && Similarity(first, current) < Options.MinSimilarityToFirst)
                    break;
                group.Add(current);
                previous = current;
            }
            return group;
        }

        public bool AreSimilar(PhotoInfo a, PhotoInfo b)
        {
            if (IsBurst(a, b))
                return true;
            if (Options.MaxSecondsBetweenShots > 0 && a.DateTaken.HasValue && b.DateTaken.HasValue
                && SecondsBetween(a, b) > Options.MaxSecondsBetweenShots)
                return false;
            return Similarity(a, b) >= Options.MinSimilarity;
        }

        private bool IsBurst(PhotoInfo a, PhotoInfo b)
        {
            return Options.BurstSeconds > 0 && a.DateTaken.HasValue && b.DateTaken.HasValue
                && SecondsBetween(a, b) <= Options.BurstSeconds;
        }

        private static double SecondsBetween(PhotoInfo a, PhotoInfo b)
        {
            return Math.Abs((a.DateTaken.Value - b.DateTaken.Value).TotalSeconds);
        }

        /// <summary>Pearson correlation of the two signatures: 1 identical, ~0 unrelated, negative opposite.</summary>
        public static double Similarity(PhotoInfo a, PhotoInfo b)
        {
            float[] x = a.Signature;
            float[] y = b.Signature;
            double sum = 0;
            for (int i = 0; i < x.Length; i++)
                sum += x[i] * y[i];
            return sum / x.Length;
        }

        /// <summary>Cached info for a photo; recomputed if the file changed (e.g. after rotating it). Null if unreadable.</summary>
        public PhotoInfo GetInfo(string path)
        {
            try
            {
                FileInfo file = new FileInfo(path);
                if (!file.Exists)
                    return null;

                if (cache.TryGetValue(path, out PhotoInfo cached)
                    && cached.Length == file.Length
                    && cached.LastWriteUtc == file.LastWriteTimeUtc)
                {
                    return cached;
                }

                PhotoInfo info = Load(path);
                info.Length = file.Length;
                info.LastWriteUtc = file.LastWriteTimeUtc;
                cache[path] = info;
                return info;
            }
            catch (Exception ex)
            {
                logger.Warn(string.Format("Could not analyze {0}: {1}", path, ex.Message));
                return null;
            }
        }

        /// <summary>Drops cached entries not in the given list, to keep memory bounded.</summary>
        public void Trim(IEnumerable<string> keep)
        {
            HashSet<string> keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            foreach (string key in cache.Keys.ToList())
            {
                if (!keepSet.Contains(key))
                    cache.TryRemove(key, out _);
            }
        }

        private static PhotoInfo Load(string path)
        {
            // Read into memory so the original file is never locked (it may be moved or rotated right after)
            byte[] bytes = File.ReadAllBytes(path);
            Rotation rotation = Rotation.Rotate0;
            DateTime? dateTaken = null;

            using (MemoryStream metadataStream = new MemoryStream(bytes))
            {
                try
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(metadataStream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0 && decoder.Frames[0].Metadata is BitmapMetadata metadata)
                    {
                        if (DateTime.TryParse(metadata.DateTaken, out DateTime taken))
                            dateTaken = taken;
                        if (metadata.GetQuery("System.Photo.Orientation") is ushort orientation)
                            rotation = ImageUtil.RotationFromExifOrientation(orientation);
                    }
                }
                catch (Exception)
                {
                    // Formats without (readable) metadata: no date, no rotation
                }
            }

            BitmapImage thumbnail = new BitmapImage();
            using (MemoryStream imageStream = new MemoryStream(bytes))
            {
                thumbnail.BeginInit();
                thumbnail.StreamSource = imageStream;
                thumbnail.CacheOption = BitmapCacheOption.OnLoad;
                thumbnail.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                thumbnail.DecodePixelWidth = ThumbnailWidth;
                thumbnail.Rotation = rotation;
                thumbnail.EndInit();
            }
            thumbnail.Freeze();

            return new PhotoInfo
            {
                Path = path,
                Signature = ComputeSignature(thumbnail),
                DateTaken = dateTaken,
                Thumbnail = thumbnail
            };
        }

        /// <summary>
        /// Shrinks the image to 16x16 grey cells (box average) and normalizes them to mean 0 / std 1.
        /// </summary>
        private static float[] ComputeSignature(BitmapSource source)
        {
            const int size = 16;
            FormatConvertedBitmap gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
            int width = gray.PixelWidth;
            int height = gray.PixelHeight;
            byte[] pixels = new byte[width * height];
            gray.CopyPixels(pixels, width, 0);

            double[] cells = new double[size * size];
            for (int cy = 0; cy < size; cy++)
            {
                int y0 = Math.Min(height - 1, cy * height / size);
                int y1 = Math.Min(height, Math.Max(y0 + 1, (cy + 1) * height / size));
                for (int cx = 0; cx < size; cx++)
                {
                    int x0 = Math.Min(width - 1, cx * width / size);
                    int x1 = Math.Min(width, Math.Max(x0 + 1, (cx + 1) * width / size));
                    long sum = 0;
                    int count = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * width;
                        for (int x = x0; x < x1; x++)
                        {
                            sum += pixels[row + x];
                            count++;
                        }
                    }
                    cells[cy * size + cx] = count > 0 ? (double)sum / count : 0;
                }
            }

            double mean = cells.Average();
            double std = Math.Sqrt(cells.Sum(v => (v - mean) * (v - mean)) / cells.Length);
            if (std < 1e-6)
                std = 1; // flat image: all zeros, correlates with nothing

            float[] signature = new float[cells.Length];
            for (int i = 0; i < cells.Length; i++)
                signature[i] = (float)((cells[i] - mean) / std);
            return signature;
        }
    }
}
