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
        // Same, but only for the central 50% of the photo, where the subject usually is. Needed because with big uniform
        // backgrounds (sky/sea/sand) the whole-photo similarity stays high even when the pose or the people change
        public double MinCenterSimilarity { get; set; } = 0.45;
        // Min similarity with the first photo of the group (stops slow drift into a different scene)
        public double MinSimilarityToFirst { get; set; } = 0.50;
        // Photos taken at most this many seconds apart (EXIF) are a burst: grouped even if they look less alike. 0 disables
        public double BurstSeconds { get; set; } = 3;
        // ...as long as they look at least this alike (whole photo), so a sudden change of scene isn't a burst
        public double MinBurstSimilarity { get; set; } = 0.15;
        // If both photos have an EXIF capture date, they must be at most this far apart (same pose shots are seconds apart;
        // 14-18 s gaps were already different shots on the same background). 0 disables the check
        public double MaxSecondsBetweenShots { get; set; } = 10;
        // Phone bursts can have 80+ frames; beyond this the group is cut and the UI says more follow
        public int MaxGroupSize { get; set; } = 100;

        public static SimilarityOptions FromConfiguration(IConfiguration configuration)
        {
            SimilarityOptions options = new SimilarityOptions();
            if (configuration == null)
                return options;

            IConfigurationSection section = configuration.GetSection("SimilarPhotos");
            if (bool.TryParse(section["Enabled"], out bool enabled)) options.Enabled = enabled;
            if (TryParseDouble(section["MinSimilarity"], out double minSimilarity)) options.MinSimilarity = minSimilarity;
            if (TryParseDouble(section["MinCenterSimilarity"], out double center)) options.MinCenterSimilarity = center;
            if (TryParseDouble(section["MinSimilarityToFirst"], out double toFirst)) options.MinSimilarityToFirst = toFirst;
            if (TryParseDouble(section["BurstSeconds"], out double burst)) options.BurstSeconds = burst;
            if (TryParseDouble(section["MinBurstSimilarity"], out double burstSimilarity)) options.MinBurstSimilarity = burstSimilarity;
            if (TryParseDouble(section["MaxSecondsBetweenShots"], out double seconds)) options.MaxSecondsBetweenShots = seconds;
            if (int.TryParse(section["MaxGroupSize"], out int maxGroup) && maxGroup >= 2) options.MaxGroupSize = maxGroup;
            return options;
        }

        private static bool TryParseDouble(string value, out double result)
        {
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        }
    }

    public class SimilarGroup
    {
        public List<PhotoInfo> Photos { get; } = new List<PhotoInfo>();
        public bool Truncated { get; set; }
    }

    public class PhotoInfo
    {
        public string Path { get; set; }
        // 16x16 grey image normalized to mean 0 / std 1, so exposure changes don't matter
        public float[] Signature { get; set; }
        // Same for the central 50% (half width x half height) of the photo
        public float[] CenterSignature { get; set; }
        // As displayed (EXIF rotation applied)
        public bool IsLandscape { get; set; }
        public DateTime? DateTaken { get; set; }
        public BitmapSource Thumbnail { get; set; }
        public long Length { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>
    /// Groups consecutive photos that look alike (same shot, same pose...): correlation of small brightness-normalized
    /// grey images of the whole photo and of its centre (subject), same orientation, plus EXIF capture time to catch bursts. (A 64-bit dHash was tried first and failed on photos with
    /// large flat areas like sky/sea/sand: near-equal neighbouring cells flip bits with tiny exposure or framing changes.)
    /// Thread-safe: meant to be called from a background task.
    /// </summary>
    public class SimilarPhotoDetector
    {
        // Large enough to look sharp as a mosaic tile; the similarity signature is computed from it too
        private const int ThumbnailWidth = 800;
        private static Logger logger = LogManager.GetCurrentClassLogger();

        private readonly ConcurrentDictionary<string, PhotoInfo> cache = new ConcurrentDictionary<string, PhotoInfo>(StringComparer.OrdinalIgnoreCase);

        public SimilarityOptions Options { get; }

        public SimilarPhotoDetector(SimilarityOptions options)
        {
            Options = options ?? new SimilarityOptions();
        }

        /// <summary>
        /// Returns the run of similar photos starting at pending[0] (just that photo if the next one is different,
        /// empty if it can't be read). Truncated is set when the run hit MaxGroupSize and the next photo would also
        /// belong to it (long bursts). progress receives the number of photos analyzed so far.
        /// </summary>
        public SimilarGroup FindGroup(IList<string> pending, CancellationToken token, IProgress<int> progress = null)
        {
            SimilarGroup result = new SimilarGroup();
            List<PhotoInfo> group = result.Photos;
            if (pending == null || pending.Count == 0)
                return result;

            PhotoInfo first = GetInfo(pending[0]);
            progress?.Report(1);
            if (first == null)
                return result;
            group.Add(first);

            PhotoInfo previous = first;
            for (int i = 1; i < pending.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                PhotoInfo current = GetInfo(pending[i]);
                progress?.Report(i + 1);
                if (current == null || !BelongsToGroup(first, previous, current))
                    break;
                if (group.Count >= Options.MaxGroupSize)
                {
                    result.Truncated = true;
                    break;
                }
                group.Add(current);
                previous = current;
            }
            return result;
        }

        private bool BelongsToGroup(PhotoInfo first, PhotoInfo previous, PhotoInfo current)
        {
            if (!AreSimilar(previous, current))
                return false;
            return IsBurst(previous, current) || Similarity(first, current) >= Options.MinSimilarityToFirst;
        }

        public bool AreSimilar(PhotoInfo a, PhotoInfo b)
        {
            // A portrait and a landscape photo are never the same shot
            if (a.IsLandscape != b.IsLandscape)
                return false;
            if (IsBurst(a, b))
                return Similarity(a, b) >= Options.MinBurstSimilarity;
            if (Options.MaxSecondsBetweenShots > 0 && a.DateTaken.HasValue && b.DateTaken.HasValue
                && SecondsBetween(a, b) > Options.MaxSecondsBetweenShots)
                return false;
            return Similarity(a, b) >= Options.MinSimilarity
                && CenterSimilarity(a, b) >= Options.MinCenterSimilarity;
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

        /// <summary>Pearson correlation of the whole-photo signatures: 1 identical, ~0 unrelated, negative opposite.</summary>
        public static double Similarity(PhotoInfo a, PhotoInfo b)
        {
            return Correlation(a.Signature, b.Signature);
        }

        /// <summary>Same for the central 50% of the photos, where the subject usually is.</summary>
        public static double CenterSimilarity(PhotoInfo a, PhotoInfo b)
        {
            return Correlation(a.CenterSignature, b.CenterSignature);
        }

        private static double Correlation(float[] x, float[] y)
        {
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

            byte[] grey = GetGreyPixels(thumbnail, out int width, out int height);
            return new PhotoInfo
            {
                Path = path,
                Signature = ComputeSignature(grey, width, 0, 0, width, height),
                CenterSignature = ComputeSignature(grey, width, width / 4, height / 4, width / 2, height / 2),
                IsLandscape = width > height,
                DateTaken = dateTaken,
                Thumbnail = thumbnail
            };
        }

        /// <summary>
        /// Grey pixels of the thumbnail, from which the signatures are computed.
        /// </summary>
        private static byte[] GetGreyPixels(BitmapSource source, out int width, out int height)
        {
            FormatConvertedBitmap gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
            width = gray.PixelWidth;
            height = gray.PixelHeight;
            byte[] pixels = new byte[width * height];
            gray.CopyPixels(pixels, width, 0);
            return pixels;
        }

        /// <summary>
        /// Shrinks a region of the grey image to 16x16 cells (box average) and normalizes them to mean 0 / std 1.
        /// </summary>
        private static float[] ComputeSignature(byte[] pixels, int stride, int left, int top, int width, int height)
        {
            const int size = 16;
            width = Math.Max(1, width);
            height = Math.Max(1, height);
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
                        int row = (top + y) * stride + left;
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
