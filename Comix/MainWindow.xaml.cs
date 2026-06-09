using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpCompress.Archives;

namespace Comix
{
    // ──────────────────────────────────────────────────────────────────────────
    //  Simple data class for the thumbnail strip
    // ──────────────────────────────────────────────────────────────────────────
    public class PageThumb
    {
        public BitmapSource Thumb { get; set; }
        public string Label { get; set; }
        public int Index { get; set; }
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  A logical "spread" — one or two physical image indices shown together
    // ──────────────────────────────────────────────────────────────────────────
    public class Spread
    {
        public int Left { get; }                     // always valid
        public int? Right { get; }                   // null when solo / wide
        public bool IsWide { get; }                  // left page is a wide scan

        public Spread(int left, int? right = null, bool isWide = false)
        {
            Left = left;
            Right = right;
            IsWide = isWide;
        }

        /// <summary>Returns display label, e.g. "3" or "4–5"</summary>
        public string Label(int total) =>
            Right.HasValue
                ? $"{Left + 1}–{Right.Value + 1} / {total}"
                : $"{Left + 1} / {total}";
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  MainWindow
    // ──────────────────────────────────────────────────────────────────────────
    public partial class MainWindow : Window
    {
        // ── raw page bytes from archive ──
        private List<byte[]> _pages = new List<byte[]>();

        // ── wide-page cache: populated lazily in BuildWidePageCache ──
        // true  = image is wider than tall (double-page scan / wide spread)
        // false = normal portrait page
        // null  = not yet measured
        private List<bool?> _wideCache = new List<bool?>();

        // ── logical spread list (rebuilt whenever double-page mode changes) ──
        // _spreadIndex is the index into _spreads for the currently shown spread
        private List<Spread> _spreads = new List<Spread>();
        private int _spreadIndex = 0;

        // ── zoom / pan state ──
        private double _zoom = 1.0;
        private Point _panOffset = new Point(0, 0);
        private bool _isPanning = false;
        private Point _panStart;
        private Point _panOffsetStart;

        private const double ZOOM_STEP = 0.15;
        private const double ZOOM_MIN = 0.05;
        private const double ZOOM_MAX = 8.0;

        // ── view mode ──
        private enum FitMode { FitPage, FitWidth, Free }
        private FitMode _fitMode = FitMode.FitPage;
        private bool _doublePage = false;

        // ── thumbnails ──
        private ObservableCollection<PageThumb> _thumbs = new ObservableCollection<PageThumb>();
        private bool _suppressThumbSelection = false;

        // ──────────────────────────────────────────────────────────────────────
        public MainWindow()
        {
            InitializeComponent();

            BtnThumbs.IsChecked = true;
            ThumbList.ItemsSource = _thumbs;

            SetupDragDrop();
            ViewerBorder.Loaded += (s, e) => PositionDropHint();
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Drag-and-drop
        // ──────────────────────────────────────────────────────────────────────
        private void SetupDragDrop()
        {
            AllowDrop = true;
            Drop += (s, e) =>
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                    LoadComic(files[0]);
            };
            DragOver += (s, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                    ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
        }

        // ──────────────────────────────────────────────────────────────────────
        //  FILE LOADING
        // ──────────────────────────────────────────────────────────────────────
        private void BtnOpen_Click(object sender, RoutedEventArgs e) => OpenFile();

        private void OpenFile()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Open Comic Book",
                Filter = "Comic Files (*.cbz;*.cbr)|*.cbz;*.cbr|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true) LoadComic(dlg.FileName);
        }

        private void LoadComic(string path)
        {
            try
            {
                Cursor = Cursors.Wait;
                _pages.Clear();
                _thumbs.Clear();
                _wideCache.Clear();
                _spreads.Clear();

                string ext = Path.GetExtension(path).ToLower();
                if (ext == ".cbz") LoadCBZ(path);
                else if (ext == ".cbr") LoadCBR(path);
                else throw new Exception("Only CBZ and CBR files are supported.");

                if (_pages.Count == 0)
                    throw new Exception("No images found in the archive.");

                // Pre-fill the wide cache with nulls (lazy measurement)
                _wideCache = Enumerable.Repeat<bool?>(null, _pages.Count).ToList();

                _spreadIndex = 0;
                _fitMode = FitMode.FitPage;
                _zoom = 1.0;
                _panOffset = new Point(0, 0);

                DropHint.Visibility = Visibility.Collapsed;
                PageContainer.Visibility = Visibility.Visible;

                Title = $"Comix — {Path.GetFileName(path)}";
                TxtStatus.Text = $"{Path.GetFileName(path)}  ({_pages.Count} pages)";

                // Eagerly measure all pages so spread layout is correct from the start.
                // This runs synchronously but is cheap (header-only decode, no pixel data).
                MeasureAllPages();

                // Build the spread list for the current double-page setting
                RebuildSpreads();

                // Build thumbnails asynchronously (low-res decode)
                BuildThumbnailsAsync();

                ShowCurrentPage();
                UpdateButtons();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading file:\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "Error loading file.";
            }
            finally
            {
                Cursor = null;
            }
        }

        private void LoadCBZ(string path)
        {
            using (var zip = ZipFile.OpenRead(path))
            {
                foreach (var entry in zip.Entries
                             .Where(e => IsImageFile(e.Name))
                             .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    using (var ms = new MemoryStream())
                    {
                        entry.Open().CopyTo(ms);
                        _pages.Add(ms.ToArray());
                    }
                }
            }
        }

        private void LoadCBR(string path)
        {
            using (var archive = ArchiveFactory.Open(path))
            {
                foreach (var entry in archive.Entries
                             .Where(e => !e.IsDirectory && IsImageFile(e.Key))
                             .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
                {
                    using (var ms = new MemoryStream())
                    {
                        entry.OpenEntryStream().CopyTo(ms);
                        _pages.Add(ms.ToArray());
                    }
                }
            }
        }

        private static bool IsImageFile(string name)
        {
            string ext = Path.GetExtension(name).ToLower();
            return ext == ".jpg" || ext == ".jpeg" || ext == ".png"
                || ext == ".gif" || ext == ".bmp" || ext == ".webp";
        }

        // ──────────────────────────────────────────────────────────────────────
        //  WIDE-PAGE MEASUREMENT (header-only, cached)
        // ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Measures every page once using header-only (DelayCreation) decode.
        /// Fills _wideCache so IsWidePage() is just a list lookup.
        /// </summary>
        private void MeasureAllPages()
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                if (_wideCache[i] == null)
                    _wideCache[i] = MeasureIsWide(i);
            }
        }

        private bool MeasureIsWide(int index)
        {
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

        // O(1) after first load
        private bool IsWidePage(int index) =>
            index >= 0 && index < _wideCache.Count && (_wideCache[index] ?? false);

        // ──────────────────────────────────────────────────────────────────────
        //  SPREAD LAYOUT
        //
        //  Rules (applied in order to every image index):
        //   1. Image 0 (cover) is always solo.
        //   2. Any wide image is always solo (it IS the spread).
        //   3. In double-page mode, pair consecutive normal portrait pages.
        //   4. In single-page mode every image is solo.
        //
        //  This means the layout is driven purely by image geometry, not by
        //  whether the index happens to be odd or even.
        // ──────────────────────────────────────────────────────────────────────
        private void RebuildSpreads()
        {
            _spreads.Clear();
            int i = 0;
            while (i < _pages.Count)
            {
                // Cover always solo
                if (i == 0)
                {
                    _spreads.Add(new Spread(i, isWide: IsWidePage(i)));
                    i++;
                    continue;
                }

                // Wide page: solo spread
                if (IsWidePage(i))
                {
                    _spreads.Add(new Spread(i, isWide: true));
                    i++;
                    continue;
                }

                // In double-page mode: pair with next page if it's also normal
                if (_doublePage && i + 1 < _pages.Count && !IsWidePage(i + 1))
                {
                    _spreads.Add(new Spread(i, i + 1));
                    i += 2;
                    continue;
                }

                // Single-page mode (or odd page left at end)
                _spreads.Add(new Spread(i));
                i++;
            }
        }

        /// <summary>
        /// Given a raw image index, find which spread contains it.
        /// Returns the spread index into _spreads.
        /// </summary>
        private int ImageIndexToSpreadIndex(int imageIndex)
        {
            for (int s = 0; s < _spreads.Count; s++)
            {
                var sp = _spreads[s];
                if (sp.Left == imageIndex || sp.Right == imageIndex)
                    return s;
            }
            return 0;
        }

        // ──────────────────────────────────────────────────────────────────────
        //  THUMBNAIL GENERATION (async, low-res decode)
        // ──────────────────────────────────────────────────────────────────────
        private async void BuildThumbnailsAsync()
        {
            var bytes = _pages.ToList();
            for (int i = 0; i < bytes.Count; i++)
            {
                int idx = i;
                var thumb = await Task.Run(() => MakeThumbnail(bytes[idx], 110));
                if (thumb == null) continue;
                thumb.Freeze();
                _thumbs.Add(new PageThumb
                {
                    Thumb = thumb,
                    Label = $"{idx + 1}",
                    Index = idx
                });
            }
            // After all thumbs are built, select the right one
            SelectThumb(_spreads.Count > 0 ? _spreads[_spreadIndex].Left : 0);
        }

        private static BitmapSource MakeThumbnail(byte[] bytes, int maxPx)
        {
            try
            {
                var bitmap = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = ms;
                    bitmap.DecodePixelWidth = maxPx;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }
                return bitmap;
            }
            catch { return null; }
        }

        private void SelectThumb(int imageIndex)
        {
            if (imageIndex < 0 || imageIndex >= _thumbs.Count) return;
            // Find the thumb whose .Index matches
            int thumbPos = -1;
            for (int i = 0; i < _thumbs.Count; i++)
            {
                if (_thumbs[i].Index == imageIndex) { thumbPos = i; break; }
            }
            if (thumbPos < 0) return;

            _suppressThumbSelection = true;
            ThumbList.SelectedIndex = thumbPos;
            ThumbList.ScrollIntoView(ThumbList.Items[thumbPos]);
            _suppressThumbSelection = false;
        }

        private void ThumbList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressThumbSelection) return;
            if (ThumbList.SelectedItem is PageThumb pt)
                GoToSpreadContaining(pt.Index);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  NAVIGATION
        // ──────────────────────────────────────────────────────────────────────
        private void BtnFirst_Click(object sender, RoutedEventArgs e) => GoToSpread(0);
        private void BtnLast_Click(object sender, RoutedEventArgs e) => GoToSpread(_spreads.Count - 1);

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            if (_spreads.Count == 0) return;
            GoToSpread(_spreadIndex + 1);
        }

        private void BtnPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_spreads.Count == 0) return;
            GoToSpread(_spreadIndex - 1);
        }

        /// <summary>Navigate to the spread that contains the given image index.</summary>
        private void GoToSpreadContaining(int imageIndex)
        {
            GoToSpread(ImageIndexToSpreadIndex(imageIndex));
        }

        private void GoToSpread(int spreadIdx)
        {
            if (_spreads.Count == 0) return;
            spreadIdx = Math.Max(0, Math.Min(_spreads.Count - 1, spreadIdx));
            _spreadIndex = spreadIdx;
            ShowCurrentPage();
        }

        private void TxtPageJump_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (int.TryParse(TxtPageJump.Text, out int pg))
                    GoToSpreadContaining(pg - 1);   // user enters 1-based image number
                TxtPageJump.Clear();
                e.Handled = true;
            }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  CORE PAGE DISPLAY
        // ──────────────────────────────────────────────────────────────────────
        private void ShowCurrentPage()
        {
            if (_pages.Count == 0 || _spreads.Count == 0) return;

            var spread = _spreads[_spreadIndex];

            var bmpA = BytesToBitmap(_pages[spread.Left]);
            if (bmpA == null) { GoToSpread(_spreadIndex + 1); return; }

            PageImageA.Source = bmpA;

            // Show second page only when the spread actually pairs two images
            BitmapImage bmpB = null;
            if (spread.Right.HasValue)
            {
                bmpB = BytesToBitmap(_pages[spread.Right.Value]);
                if (bmpB != null)
                {
                    PageImageB.Source = bmpB;
                    PageImageB.Visibility = Visibility.Visible;
                }
                else
                {
                    PageImageB.Source = null;
                    PageImageB.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                PageImageB.Source = null;
                PageImageB.Visibility = Visibility.Collapsed;
            }

            // Natural (unscaled) spread dimensions
            double naturalW = bmpA.PixelWidth + (bmpB != null ? bmpB.PixelWidth + 2 : 0);
            double naturalH = bmpB != null
                              ? Math.Max(bmpA.PixelHeight, bmpB.PixelHeight)
                              : bmpA.PixelHeight;

            double vW = ViewerBorder.ActualWidth;
            double vH = ViewerBorder.ActualHeight;

            switch (_fitMode)
            {
                case FitMode.FitPage:
                    if (vW > 0 && vH > 0 && naturalW > 0 && naturalH > 0)
                        _zoom = Math.Min(vW / naturalW, vH / naturalH);
                    break;
                case FitMode.FitWidth:
                    if (vW > 0 && naturalW > 0)
                        _zoom = vW / naturalW;
                    break;
                    // FitMode.Free: keep _zoom
            }

            _zoom = Math.Max(ZOOM_MIN, Math.Min(ZOOM_MAX, _zoom));

            PageImageA.Width = bmpA.PixelWidth * _zoom;
            PageImageA.Height = bmpA.PixelHeight * _zoom;

            if (bmpB != null)
            {
                PageImageB.Width = bmpB.PixelWidth * _zoom;
                PageImageB.Height = bmpB.PixelHeight * _zoom;
            }

            double scaledW = naturalW * _zoom;
            double scaledH = naturalH * _zoom;

            double offsetX = (vW - scaledW) / 2;
            double offsetY = (vH - scaledH) / 2;

            _panOffset = _fitMode == FitMode.Free
                ? ClampPan(_panOffset, scaledW, scaledH, vW, vH)
                : new Point(offsetX, offsetY);

            Canvas.SetLeft(PageContainer, _panOffset.X);
            Canvas.SetTop(PageContainer, _panOffset.Y);

            TxtZoom.Text = $"{(int)(_zoom * 100)}%";

            // Status bar: show dimensions of left page (+ right if paired)
            TxtImageInfo.Text = bmpB != null
                ? $"{bmpA.PixelWidth}×{bmpA.PixelHeight}  |  {bmpB.PixelWidth}×{bmpB.PixelHeight}"
                : $"{bmpA.PixelWidth}×{bmpA.PixelHeight}";

            UpdatePageInfo();
            UpdateButtons();
            SelectThumb(spread.Left);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  ZOOM / PAN CORE
        // ──────────────────────────────────────────────────────────────────────
        private void ApplyZoomAndCenter(bool keepPan = false)
        {
            if (PageImageA.Source == null) return;

            var bmpA = (BitmapImage)PageImageA.Source;
            PageImageA.Width = bmpA.PixelWidth * _zoom;
            PageImageA.Height = bmpA.PixelHeight * _zoom;

            double naturalW = bmpA.PixelWidth;
            double naturalH = bmpA.PixelHeight;

            if (PageImageB.Visibility == Visibility.Visible && PageImageB.Source != null)
            {
                var bmpB = (BitmapImage)PageImageB.Source;
                PageImageB.Width = bmpB.PixelWidth * _zoom;
                PageImageB.Height = bmpB.PixelHeight * _zoom;
                naturalW += bmpB.PixelWidth + 2;
                naturalH = Math.Max(naturalH, bmpB.PixelHeight);
            }

            double scaledW = naturalW * _zoom;
            double scaledH = naturalH * _zoom;
            double vW = ViewerBorder.ActualWidth;
            double vH = ViewerBorder.ActualHeight;

            _panOffset = keepPan
                ? ClampPan(_panOffset, scaledW, scaledH, vW, vH)
                : new Point((vW - scaledW) / 2, (vH - scaledH) / 2);

            Canvas.SetLeft(PageContainer, _panOffset.X);
            Canvas.SetTop(PageContainer, _panOffset.Y);

            TxtZoom.Text = $"{(int)(_zoom * 100)}%";
        }

        private Point ClampPan(Point offset, double scaledW, double scaledH,
                               double vW, double vH)
        {
            double cx = (vW - scaledW) / 2;
            double cy = (vH - scaledH) / 2;

            double minX = scaledW > vW ? vW - scaledW : cx;
            double maxX = scaledW > vW ? 0 : cx;
            double minY = scaledH > vH ? vH - scaledH : cy;
            double maxY = scaledH > vH ? 0 : cy;

            return new Point(
                Math.Max(minX, Math.Min(maxX, offset.X)),
                Math.Max(minY, Math.Min(maxY, offset.Y)));
        }

        // ──────────────────────────────────────────────────────────────────────
        //  MOUSE: wheel zoom (cursor-centred) + drag-to-pan
        // ──────────────────────────────────────────────────────────────────────
        private void Viewer_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (PageImageA.Source == null) return;

            Point mousePos = e.GetPosition(ViewerBorder);
            double factor = e.Delta > 0 ? (1 + ZOOM_STEP) : (1 - ZOOM_STEP);
            double newZoom = Math.Max(ZOOM_MIN, Math.Min(ZOOM_MAX, _zoom * factor));

            double scaledW = PageImageA.Width
                           + (PageImageB.Visibility == Visibility.Visible ? PageImageB.Width + 2 : 0);
            double scaledH = PageImageA.Height;

            if (scaledW > 0 && scaledH > 0)
            {
                double relX = (mousePos.X - _panOffset.X) / scaledW;
                double relY = (mousePos.Y - _panOffset.Y) / scaledH;
                double newW = scaledW * (newZoom / _zoom);
                double newH = scaledH * (newZoom / _zoom);
                double vW = ViewerBorder.ActualWidth;
                double vH = ViewerBorder.ActualHeight;

                _panOffset = ClampPan(
                    new Point(mousePos.X - relX * newW, mousePos.Y - relY * newH),
                    newW, newH, vW, vH);
            }

            _zoom = newZoom;
            _fitMode = FitMode.Free;

            ApplyZoomAndCenter(keepPan: true);
            e.Handled = true;
        }

        private void Viewer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_pages.Count == 0) return;

            if (e.ClickCount == 2)
            {
                if (_fitMode == FitMode.Free)
                {
                    _fitMode = FitMode.FitPage;
                    ShowCurrentPage();
                }
                else
                {
                    _fitMode = FitMode.Free;
                    _zoom = 2.0;
                    ApplyZoomAndCenter(keepPan: false);
                }
                return;
            }

            _isPanning = true;
            _panStart = e.GetPosition(ViewerBorder);
            _panOffsetStart = _panOffset;
            ViewerBorder.Cursor = Cursors.SizeAll;
            ((UIElement)sender).CaptureMouse();
        }

        private void Viewer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _isPanning = false;
            ViewerBorder.Cursor = Cursors.Arrow;
            ((UIElement)sender).ReleaseMouseCapture();
        }

        private void Viewer_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanning) return;

            Point current = e.GetPosition(ViewerBorder);
            double dx = current.X - _panStart.X;
            double dy = current.Y - _panStart.Y;

            double scaledW = PageImageA.Width
                           + (PageImageB.Visibility == Visibility.Visible ? PageImageB.Width + 2 : 0);
            double scaledH = PageImageA.Height;
            double vW = ViewerBorder.ActualWidth;
            double vH = ViewerBorder.ActualHeight;

            _panOffset = ClampPan(
                new Point(_panOffsetStart.X + dx, _panOffsetStart.Y + dy),
                scaledW, scaledH, vW, vH);

            Canvas.SetLeft(PageContainer, _panOffset.X);
            Canvas.SetTop(PageContainer, _panOffset.Y);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  VIEWER RESIZE
        // ──────────────────────────────────────────────────────────────────────
        private void Viewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_pages.Count > 0)
            {
                if (_fitMode != FitMode.Free)
                    ShowCurrentPage();
                else
                    ApplyZoomAndCenter(keepPan: true);
            }
            else
            {
                PositionDropHint();
            }
        }

        private void PositionDropHint()
        {
            DropHint.Width = ViewerBorder.ActualWidth;
            DropHint.Height = ViewerBorder.ActualHeight;
            Canvas.SetLeft(DropHint, 0);
            Canvas.SetTop(DropHint, 0);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  ZOOM CONTROLS
        // ──────────────────────────────────────────────────────────────────────
        private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
        {
            _fitMode = FitMode.Free;
            _zoom = Math.Min(ZOOM_MAX, _zoom * (1 + ZOOM_STEP));
            ApplyZoomAndCenter(keepPan: false);
        }
        private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
        {
            _fitMode = FitMode.Free;
            _zoom = Math.Max(ZOOM_MIN, _zoom * (1 - ZOOM_STEP));
            ApplyZoomAndCenter(keepPan: false);
        }
        private void BtnFit_Click(object sender, RoutedEventArgs e)
        {
            _fitMode = FitMode.FitPage;
            ShowCurrentPage();
        }
        private void BtnFitW_Click(object sender, RoutedEventArgs e)
        {
            _fitMode = FitMode.FitWidth;
            ShowCurrentPage();
        }
        private void Btn100_Click(object sender, RoutedEventArgs e)
        {
            _fitMode = FitMode.Free;
            _zoom = 1.0;
            ApplyZoomAndCenter(keepPan: false);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  VIEW MODES
        // ──────────────────────────────────────────────────────────────────────
        private void BtnDoublePage_Changed(object sender, RoutedEventArgs e)
        {
            _doublePage = BtnDoublePage.IsChecked == true;
            if (_pages.Count > 0)
            {
                // Remember which image we were on, then rebuild layout
                int imageIndex = _spreads.Count > 0 ? _spreads[_spreadIndex].Left : 0;
                RebuildSpreads();
                _spreadIndex = ImageIndexToSpreadIndex(imageIndex);
                ShowCurrentPage();
            }
        }

        private void BtnThumbs_Changed(object sender, RoutedEventArgs e)
        {
            if (ThumbCol == null) return;

            bool show = BtnThumbs.IsChecked == true;
            var grid = (Grid)((Border)ThumbList.Parent).Parent;

            ThumbCol.Width = show ? new GridLength(130) : new GridLength(0);
            grid.ColumnDefinitions[1].Width = show ? new GridLength(4) : new GridLength(0);
        }

        // ──────────────────────────────────────────────────────────────────────
        //  KEYBOARD
        // ──────────────────────────────────────────────────────────────────────
        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (TxtPageJump.IsFocused) return;

            switch (e.Key)
            {
                case Key.O when Keyboard.Modifiers == ModifierKeys.Control:
                    OpenFile(); break;
                case Key.Right:
                case Key.PageDown:
                case Key.Space:
                    BtnNext_Click(null, null); break;
                case Key.Left:
                case Key.PageUp:
                case Key.Back:
                    BtnPrev_Click(null, null); break;
                case Key.Home:
                    BtnFirst_Click(null, null); break;
                case Key.End:
                    BtnLast_Click(null, null); break;
                case Key.Add:
                case Key.OemPlus:
                    BtnZoomIn_Click(null, null); break;
                case Key.Subtract:
                case Key.OemMinus:
                    BtnZoomOut_Click(null, null); break;
                case Key.D1:
                case Key.NumPad1:
                    Btn100_Click(null, null); break;
                case Key.F:
                    BtnFit_Click(null, null); break;
                case Key.W:
                    BtnFitW_Click(null, null); break;
                case Key.D:
                    BtnDoublePage.IsChecked = !BtnDoublePage.IsChecked; break;
                case Key.T:
                    BtnThumbs.IsChecked = !BtnThumbs.IsChecked; break;
            }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  UI HELPERS
        // ──────────────────────────────────────────────────────────────────────
        private void UpdatePageInfo()
        {
            if (_pages.Count == 0 || _spreads.Count == 0)
            {
                TxtPageInfo.Text = "—";
                return;
            }
            TxtPageInfo.Text = _spreads[_spreadIndex].Label(_pages.Count);
        }

        private void UpdateButtons()
        {
            bool has = _spreads.Count > 0;
            bool canPrev = has && _spreadIndex > 0;
            bool canNext = has && _spreadIndex < _spreads.Count - 1;

            BtnFirst.IsEnabled = canPrev;
            BtnPrev.IsEnabled = canPrev;
            BtnNext.IsEnabled = canNext;
            BtnLast.IsEnabled = canNext;
            BtnZoomIn.IsEnabled = has;
            BtnZoomOut.IsEnabled = has;
            BtnFit.IsEnabled = has;
            BtnFitW.IsEnabled = has;
            Btn100.IsEnabled = has;
            BtnDoublePage.IsEnabled = has;
        }

        // ──────────────────────────────────────────────────────────────────────
        //  IMAGE DECODE
        // ──────────────────────────────────────────────────────────────────────
        private static BitmapImage BytesToBitmap(byte[] bytes)
        {
            try
            {
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                }
                return bmp;
            }
            catch
            {
                // Return a 1×1 blank bitmap rather than null/crash
                var wb = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgr32, null);
                wb.Freeze();
                return null;
            }
        }
    }
}