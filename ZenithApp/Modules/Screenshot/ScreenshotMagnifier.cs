using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZenithApp.Modules.Screenshot;

/// <summary>
/// Чистая круглая лупа с сеткой пикселей для точного позиционирования курсора при выборе области.
/// Поддерживает масштабирование колёсиком мыши или клавишами +/-.
/// </summary>
public sealed class ScreenshotMagnifier : Border
{
    private readonly PixelGridElement _pixelGridElement;
    private readonly TranslateTransform _translateTransform;

    private int _zoom;
    private int _gridSize;
    private double _cachedDiameter;

    public event Action<int>? ZoomChanged;

    public int Zoom
    {
        get => _zoom;
        set
        {
            int clamped = Math.Clamp(value, 2, 24);
            if (_zoom != clamped)
            {
                _zoom = clamped;
                UpdateGridSettings();
                ZoomChanged?.Invoke(_zoom);
            }
        }
    }

    public int GridSize
    {
        get => _gridSize;
        set
        {
            int odd = Math.Clamp(value % 2 == 0 ? value + 1 : value, 5, 25);
            if (_gridSize != odd)
            {
                _gridSize = odd;
                UpdateGridSettings();
            }
        }
    }

    public ScreenshotMagnifier(int initialZoom = 8, int initialGridSize = 11)
    {
        _zoom = Math.Clamp(initialZoom, 2, 24);
        _gridSize = Math.Clamp(initialGridSize % 2 == 0 ? initialGridSize + 1 : initialGridSize, 5, 25);

        IsHitTestVisible = false;
        Background = System.Windows.Media.Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);

        _translateTransform = new TranslateTransform();
        RenderTransform = _translateTransform;

        _pixelGridElement = new PixelGridElement(_gridSize, _zoom);
        Child = _pixelGridElement;
        _cachedDiameter = _pixelGridElement.Diameter;
    }

    private void UpdateGridSettings()
    {
        _pixelGridElement.UpdateSettings(_gridSize, _zoom);
        _cachedDiameter = _pixelGridElement.Diameter;
    }

    public void AdjustZoom(int delta)
    {
        Zoom += delta;
    }

    /// <summary>
    /// Обновляет выборку пикселей сетки и позиционирует круглую лупу рядом с курсором.
    /// </summary>
    public void Update(
        System.Drawing.Bitmap screenBmp,
        int cursorPxX,
        int cursorPxY,
        System.Windows.Point cursorDip,
        double overlayWidthDip,
        double overlayHeightDip)
    {
        _pixelGridElement.SampleFromBitmap(screenBmp, cursorPxX, cursorPxY);
        UpdatePosition(cursorDip, overlayWidthDip, overlayHeightDip);
    }

    private void UpdatePosition(System.Windows.Point cursorDip, double overlayWidthDip, double overlayHeightDip)
    {
        double width = _cachedDiameter > 0 ? _cachedDiameter : 110;
        double height = width;

        double radius = width / 2.0;
        const double desiredEdgeGap = 16.0;
        double sqrt2 = Math.Sqrt(2.0);
        double offset = Math.Max(-radius * 0.15, (desiredEdgeGap - radius * (sqrt2 - 1.0)) / sqrt2);

        double left = cursorDip.X + offset;
        double top = cursorDip.Y + offset;

        if (left + width > overlayWidthDip - 10)
        {
            left = cursorDip.X - width - offset;
        }

        if (top + height > overlayHeightDip - 10)
        {
            top = cursorDip.Y - height - offset;
        }

        left = Math.Max(10, Math.Min(left, overlayWidthDip - width - 10));
        top = Math.Max(10, Math.Min(top, overlayHeightDip - height - 10));

        // Перемещаем через RenderTransform, чтобы не запускать перекомпоновку всего Canvas на каждом кадре
        _translateTransform.X = left;
        _translateTransform.Y = top;
    }

    /// <summary>
    /// Круглый элемент отрисовки увеличенной сетки пикселей с перекрестием центрального пикселя.
    /// </summary>
    private sealed class PixelGridElement : FrameworkElement
    {
        private int _gridSize;
        private int _zoom;
        private WriteableBitmap _pixelBitmap = null!;
        private byte[] _pixelBuffer = Array.Empty<byte>();
        private readonly byte[] _rowBuffer = new byte[25 * 4];

        private Geometry _clipGeometry = Geometry.Empty;
        private Geometry _gridGeometry = Geometry.Empty;

        private readonly Pen _gridPen;
        private readonly Pen _centerOuterPen;
        private readonly Pen _centerInnerPen;
        private readonly Pen _crosshairPen;
        private readonly Pen _outerHaloPen;
        private readonly Pen _outerDarkRingPen;
        private readonly Pen _outerLightRingPen;

        public double Diameter { get; private set; }

        public PixelGridElement(int gridSize, int zoom)
        {
            _gridSize = gridSize;
            _zoom = zoom;

            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);

            _gridPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 255, 255, 255)), 0.6);
            _gridPen.Freeze();

            _centerOuterPen = new Pen(System.Windows.Media.Brushes.Black, 2.2);
            _centerOuterPen.Freeze();

            _centerInnerPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 60, 60)), 1.2);
            _centerInnerPen.Freeze();

            _crosshairPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 255, 60, 60)), 1.0);
            _crosshairPen.Freeze();

            _outerHaloPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(75, 0, 0, 0)), 5.5);
            _outerHaloPen.Freeze();

            _outerDarkRingPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(190, 15, 15, 18)), 3.0);
            _outerDarkRingPen.Freeze();

            _outerLightRingPen = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 255, 255, 255)), 1.4);
            _outerLightRingPen.Freeze();

            UpdateSettings(gridSize, zoom);
        }

        public void UpdateSettings(int gridSize, int zoom)
        {
            bool sizeChanged = _gridSize != gridSize || _pixelBitmap == null;
            _gridSize = gridSize;
            _zoom = zoom;
            double cellSize = GetCellSize();
            Diameter = _gridSize * cellSize;
            Width = Diameter;
            Height = Diameter;

            if (sizeChanged)
            {
                _pixelBitmap = new WriteableBitmap(_gridSize, _gridSize, 96, 96, PixelFormats.Bgra32, null);
                _pixelBuffer = new byte[_gridSize * _gridSize * 4];
            }

            RebuildCachedGeometries(cellSize);
            InvalidateMeasure();
            InvalidateVisual();
        }

        private void RebuildCachedGeometries(double cellSize)
        {
            double half = Diameter / 2.0;
            var clip = new EllipseGeometry(new System.Windows.Point(half, half), half - 1.5, half - 1.5);
            clip.Freeze();
            _clipGeometry = clip;

            var grid = new StreamGeometry();
            using (var ctx = grid.Open())
            {
                for (int i = 1; i < _gridSize; i++)
                {
                    double pos = i * cellSize;
                    ctx.BeginFigure(new System.Windows.Point(pos, 0), false, false);
                    ctx.LineTo(new System.Windows.Point(pos, Diameter), true, false);
                    ctx.BeginFigure(new System.Windows.Point(0, pos), false, false);
                    ctx.LineTo(new System.Windows.Point(Diameter, pos), true, false);
                }
            }
            grid.Freeze();
            _gridGeometry = grid;
        }

        private double GetCellSize() => Math.Max(4, _zoom + 2);

        public void SampleFromBitmap(System.Drawing.Bitmap bmp, int centerX, int centerY)
        {
            int maxW = bmp.Width - 1;
            int maxH = bmp.Height - 1;
            if (maxW < 0 || maxH < 0) return;

            int radius = _gridSize / 2;
            int minX = Math.Clamp(centerX - radius, 0, maxW);
            int maxSampleX = Math.Clamp(centerX + radius, 0, maxW);
            int minY = Math.Clamp(centerY - radius, 0, maxH);
            int maxSampleY = Math.Clamp(centerY + radius, 0, maxH);

            int sampleW = maxSampleX - minX + 1;
            int sampleH = maxSampleY - minY + 1;

            var rect = new System.Drawing.Rectangle(minX, minY, sampleW, sampleH);
            var bmpData = bmp.LockBits(rect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int copyBytes = sampleW * 4;
                int stride = _gridSize * 4;

                for (int dy = -radius; dy <= radius; dy++)
                {
                    int sampleY = Math.Clamp(centerY + dy, minY, maxSampleY);
                    IntPtr rowPtr = IntPtr.Add(bmpData.Scan0, (sampleY - minY) * bmpData.Stride);
                    Marshal.Copy(rowPtr, _rowBuffer, 0, copyBytes);

                    int dstRowOffset = (dy + radius) * stride;
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int sampleX = Math.Clamp(centerX + dx, minX, maxSampleX);
                        int srcOffset = (sampleX - minX) * 4;
                        int dstOffset = dstRowOffset + (dx + radius) * 4;

                        _pixelBuffer[dstOffset] = _rowBuffer[srcOffset];
                        _pixelBuffer[dstOffset + 1] = _rowBuffer[srcOffset + 1];
                        _pixelBuffer[dstOffset + 2] = _rowBuffer[srcOffset + 2];
                        _pixelBuffer[dstOffset + 3] = 255;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bmpData);
            }

            _pixelBitmap.WritePixels(new Int32Rect(0, 0, _gridSize, _gridSize), _pixelBuffer, _gridSize * 4, 0);
        }

        protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize)
        {
            return new System.Windows.Size(Diameter, Diameter);
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            double cellSize = GetCellSize();
            int radius = _gridSize / 2;
            double half = Diameter / 2.0;
            var center = new System.Windows.Point(half, half);

            dc.PushClip(_clipGeometry);

            // 1. Быстрая отрисовка увеличенных пикселей и предрасчитанной сетки
            dc.DrawImage(_pixelBitmap, new Rect(0, 0, Diameter, Diameter));
            dc.DrawGeometry(null, _gridPen, _gridGeometry);

            // 2. Перекрестие к центральному пикселю
            double centerLeft = radius * cellSize;
            double centerTop = radius * cellSize;
            double midX = centerLeft + cellSize / 2.0;
            double midY = centerTop + cellSize / 2.0;

            dc.DrawLine(_crosshairPen, new System.Windows.Point(midX, 0), new System.Windows.Point(midX, centerTop));
            dc.DrawLine(_crosshairPen, new System.Windows.Point(midX, centerTop + cellSize), new System.Windows.Point(midX, Diameter));
            dc.DrawLine(_crosshairPen, new System.Windows.Point(0, midY), new System.Windows.Point(centerLeft, midY));
            dc.DrawLine(_crosshairPen, new System.Windows.Point(centerLeft + cellSize, midY), new System.Windows.Point(Diameter, midY));

            // 3. Рамка центрального пикселя
            var centerRect = new Rect(centerLeft, centerTop, cellSize, cellSize);
            dc.DrawRectangle(null, _centerOuterPen, centerRect);
            dc.DrawRectangle(null, _centerInnerPen, centerRect);

            dc.Pop();

            // 4. Аккуратная круглая окантовка по краю (без дорогого DropShadowEffect)
            double ringRadius = Math.Max(1.0, half - 1.5);
            dc.DrawEllipse(null, _outerHaloPen, center, ringRadius, ringRadius);
            dc.DrawEllipse(null, _outerDarkRingPen, center, ringRadius, ringRadius);
            dc.DrawEllipse(null, _outerLightRingPen, center, ringRadius, ringRadius);
        }
    }
}
