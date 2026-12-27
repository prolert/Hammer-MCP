namespace HammerMcp.Core.Images;

/// <summary>Detect an unavailable camera render surface from raw 32-bit RGB rows. No image decoding or desktop APIs.</summary>
public sealed class ViewportFrameContent
{
    private readonly int _width, _height, _right, _bottom, _innerLeft, _innerRight, _innerTop, _innerBottom;
    private int _rows;
    private bool _hasPixel, _varied, _hasInnerPixel, _innerVaried;
    private long _innerPixels, _innerWhitePixels;
    private uint _first, _innerFirst;

    public ViewportFrameContent(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions must be positive.");
        (_width, _height, _right, _bottom) = (width, height, width - 2, height - 2);
        // Exclude the camera label and border first. The additional inset catches resampled or stale
        // edge chrome without allowing a handful of corner pixels to validate an empty render surface.
        // Keep this small and fixed: a percentage inset would discard genuine dark geometry near
        // the edges of a large viewport. Four extra pixels cover the thin scaled-border artifacts.
        const int horizontalInset = 4, verticalInset = 4;
        (_innerLeft, _innerRight) = (2 + horizontalInset, _right - horizontalInset);
        (_innerTop, _innerBottom) = (32 + verticalInset, _bottom - verticalInset);
    }

    /// <summary>Rows in display order. RGB occupies the low 24 bits; the unused alpha/padding byte is ignored.</summary>
    public void AddRow(ReadOnlySpan<uint> pixels)
    {
        if (pixels.Length != _width)
            throw new ArgumentException("Supply exactly one complete frame row.", nameof(pixels));
        if (_rows >= _height)
            throw new InvalidOperationException("All frame rows have already been supplied.");
        var y = _rows++;
        if (y < 32 || y >= _bottom)
            return;
        for (var x = 2; x < _right; x++)
        {
            var pixel = pixels[x] & 0x00ff_ffffu;
            if (!_hasPixel)
            {
                _first = pixel;
                _hasPixel = true;
            }
            else
                _varied |= pixel != _first;
            if (x < _innerLeft || x >= _innerRight || y < _innerTop || y >= _innerBottom)
                continue;
            if (!_hasInnerPixel)
            {
                _innerFirst = pixel;
                _hasInnerPixel = true;
            }
            else
                _innerVaried |= pixel != _innerFirst;
            _innerPixels++;
            if ((pixel & 255) >= 250 && ((pixel >> 8) & 255) >= 250 && ((pixel >> 16) & 255) >= 250)
                _innerWhitePixels++;
        }
    }

    /// <summary>2D views bypass this test. Any nonuniform dark interior, including one-pixel wireframes, is retained.</summary>
    public bool IsBlank(bool camera = true)
    {
        if (!camera)
            return false;
        if (_rows != _height)
            throw new InvalidOperationException("Supply every frame row before evaluating its content.");
        if (!_varied)
            return true;
        var innerBlack = (_innerFirst & 255) <= 8 && ((_innerFirst >> 8) & 255) <= 8 && ((_innerFirst >> 16) & 255) <= 8;
        // A thin leftover line over an otherwise white unavailable surface is still unusable.
        // Inactive desktops sometimes retain several title bars over the blank surface.
        var nearWhiteSurface = _innerPixels > 0 && _innerWhitePixels / (double)_innerPixels >= .95;
        return _hasInnerPixel && (nearWhiteSurface || (!_innerVaried && innerBlack));
    }
}
