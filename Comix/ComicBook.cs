using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows.Media.Imaging;
using SharpCompress.Archives;

namespace Comix
{
    /// <summary>
    /// One display slot in double-page mode.
    /// A wide page occupies a solo slot (RightIndex == -1).
    /// Two normal pages share a slot.
    /// </summary>
    public class PageSlot
    {
        /// <summary>Always valid (0-based page index).</summary>
        public int LeftIndex { get; }

        /// <summary>-1 when this slot holds only one page (wide spread or last odd page).</summary>
        public int RightIndex { get; }

        public bool IsSolo => RightIndex < 0;

        public PageSlot(int left, int right = -1)
        {
            LeftIndex  = left;
            RightIndex = right;
        }

        public override string ToString() =>
            IsSolo ? $"[{LeftIndex}]" : $"[{LeftIndex}|{RightIndex}]";
    }

    public class ComicBook
    {
        // ── raw image bytes, one entry per archive image ──
        private readonly List<byte[]> _pages = new List<byte[]>();

        // ── pre-built layout index for double-page mode ──
        // Index 0 is always the cover (solo). Built after load.
        private List<PageSlot> _slots = new List<PageSlot>();

        public int PageCount  => _pages.Count;
        public int SlotCount  => _slots.Count;

        // ──────────────────────────────────────────────────────────────────────
        //  LOADING
        // ──────────────────────────────────────────────────────────────────────
        public void Load(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"File not found: {filePath}");

            _pages.Clear();
            _slots.Clear();

            string extension = Path.GetExtension(filePath).ToLowerInvariant();

            if      (extension == ".cbz") LoadCbz(filePath);
            else if (extension == ".cbr") LoadCbr(filePath);
            else throw new NotSupportedException($"Unsupported file format: {extension}");

            if (_pages.Count == 0)
                throw new InvalidOperationException("No valid images found in the archive");

            BuildSlots();
        }

        private void LoadCbz(string filePath)
        {
            using (var archive = ZipFile.OpenRead(filePath))
            {
                var entries = archive.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name) && IsImageFile(e.Name))
                    .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var entry in entries)
                {
                    using (var stream    = entry.Open())
                    using (var memStream = new MemoryStream())
                    {
                        stream.CopyTo(memStream);
                        _pages.Add(memStream.ToArray());
                    }
                }
            }
        }

        private void LoadCbr(string filePath)
        {
            using (var archive = ArchiveFactory.Open(filePath))
            {
                var entries = archive.Entries
                    .Where(e => !e.IsDirectory && IsImageFile(e.Key))
                    .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var entry in entries)
                {
                    using (var stream    = entry.OpenEntryStream())
                    using (var memStream = new MemoryStream())
                    {
                        stream.CopyTo(memStream);
                        _pages.Add(memStream.ToArray());
                    }
                }
            }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  LAYOUT INDEX
        // ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Walk every page once and decide how pages pair up.
        ///
        /// Rules:
        ///   • Page 0 (cover) is always a solo slot.
        ///   • Any wide page gets its own solo slot and resets the pairing parity
        ///     for everything that follows, because it consumed an odd position.
        ///   • Normal pages are paired left+right; if the last one has no partner
        ///     it gets a solo slot too.
        /// </summary>
        private void BuildSlots()
        {
            _slots.Clear();

            int i = 0;

            // Page 0 is always the cover — shown alone.
            if (_pages.Count > 0)
            {
                _slots.Add(new PageSlot(0));
                i = 1;
            }

            // Walk the rest and pair them up, resetting after every wide page.
            while (i < _pages.Count)
            {
                if (IsWidePage(i))
                {
                    // Wide page: solo slot, move on; parity resets automatically
                    // because we consumed exactly one index before the next pair.
                    _slots.Add(new PageSlot(i));
                    i++;
                }
                else if (i + 1 < _pages.Count && !IsWidePage(i + 1))
                {
                    // Two consecutive normal pages: pair them.
                    _slots.Add(new PageSlot(i, i + 1));
                    i += 2;
                }
                else
                {
                    // Last page with no partner (or next is wide): solo.
                    _slots.Add(new PageSlot(i));
                    i++;
                }
            }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  SLOT ACCESSORS
        // ──────────────────────────────────────────────────────────────────────

        public PageSlot GetSlot(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Count)
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            return _slots[slotIndex];
        }

        /// <summary>
        /// Return the slot that contains the given page index.
        /// Used when the user jumps to an arbitrary page (thumbnail click, page-jump box).
        /// </summary>
        public int SlotIndexForPage(int pageIndex)
        {
            for (int s = 0; s < _slots.Count; s++)
            {
                var slot = _slots[s];
                if (slot.LeftIndex == pageIndex || slot.RightIndex == pageIndex)
                    return s;
            }
            // Fallback — should never happen if BuildSlots is correct.
            return 0;
        }

        // ──────────────────────────────────────────────────────────────────────
        //  PAGE DATA
        // ──────────────────────────────────────────────────────────────────────
        public byte[] GetPage(int index)
        {
            if (index < 0 || index >= _pages.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _pages[index];
        }

        // ──────────────────────────────────────────────────────────────────────
        //  HELPERS
        // ──────────────────────────────────────────────────────────────────────
        public bool IsWidePage(int index)
        {
            if (index < 0 || index >= _pages.Count) return false;
            try
            {
                using (var ms = new MemoryStream(_pages[index]))
                {
                    var frame = BitmapFrame.Create(ms,
                        BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    return frame.PixelWidth > frame.PixelHeight;
                }
            }
            catch { return false; }
        }

        private static bool IsImageFile(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext == ".jpg"  || ext == ".jpeg" ||
                   ext == ".png"  || ext == ".gif"  ||
                   ext == ".bmp"  || ext == ".webp";
        }
    }
}