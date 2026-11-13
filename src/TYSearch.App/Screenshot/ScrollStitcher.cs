using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TYSearch.App.Screenshot;

internal enum StitchResult { Added, Duplicate, Unmatched, LimitReached, Overlap, Recovered }
internal enum ScrollDirection { Vertical, Horizontal }

// Both axis directions share one coordinate space; uncertain alignment preserves accepted state.
internal sealed class ScrollStitcher
{
    private readonly int _frameWidth;
    private readonly int _frameHeight;
    private readonly int _frameLength;
    private readonly int _crossLength;
    private readonly bool _horizontal;
    private readonly List<(byte[] Pixels, int Length)> _strips = new();
    private byte[] _previous;
    private int _previousStart;
    private int _fixedLeading;
    private int _fixedTrailing;
    private bool _bandsLocked;
    private ulong[]? _recoveryRows;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Frames { get; private set; } = 1;
    public int LastAdvance { get; private set; }
    private int Length => _horizontal ? Width : Height;

    public ScrollStitcher(BitmapSource first, ScrollDirection direction = ScrollDirection.Vertical)
    {
        if (direction is not (ScrollDirection.Vertical or ScrollDirection.Horizontal))
            throw new ArgumentOutOfRangeException(nameof(direction));
        _horizontal = direction == ScrollDirection.Horizontal;
        Width = _frameWidth = first.PixelWidth; Height = _frameHeight = first.PixelHeight;
        _frameLength = _horizontal ? _frameWidth : _frameHeight;
        _crossLength = _horizontal ? _frameHeight : _frameWidth;
        if (_crossLength < 32 || _frameLength < 64 || Width > 32700 || Height > 32700
            || (long)Width * Height > CaptureBackend.MaximumPixels)
            throw new InvalidOperationException("长截图沿滚动方向至少64像素、另一方向至少32像素，且不能超过尺寸或像素上限。");
        _previous = Pixels(first);
        _strips.Add((_previous, _frameLength));
    }

    public StitchResult Append(BitmapSource frame)
    {
        if (frame.PixelWidth != _frameWidth || frame.PixelHeight != _frameHeight) return StitchResult.Unmatched;
        var current = Pixels(frame);
        if (Difference(current, 0) < .35) return StitchResult.Duplicate;
        var (fixedLeading, fixedTrailing) = _bandsLocked ? (_fixedLeading, _fixedTrailing) : StationaryBands(current);
        if (_bandsLocked && !FixedBandsMatch(current)) return StitchResult.Unmatched;
        var bodyLength = _frameLength - fixedLeading - fixedTrailing;
        var maxAdvance = bodyLength - Math.Max(32, bodyLength / 5);
        var scores = new double[maxAdvance * 2 + 1];
        var best = double.MaxValue; var advance = 0;
        for (var shift = -maxAdvance; shift <= maxAdvance; shift++)
        {
            var score = scores[shift + maxAdvance] = Difference(current, shift, fixedLeading, fixedTrailing);
            if (shift == 0) continue;
            if (score < best) { best = score; advance = shift; }
        }
        var alternative = double.MaxValue;
        for (var shift = -maxAdvance; shift <= maxAdvance; shift++)
            if (shift != advance) alternative = Math.Min(alternative, scores[shift + maxAdvance]);
        if (best > 6) return Recover(current);
        // Sparse text can dilute sample scores; accept it only with unique exact pixel evidence.
        if (alternative < best + 1.5 && !UniqueExactAdvance(current, fixedLeading, fixedTrailing, scores, best, maxAdvance, out advance))
            return Recover(current);
        if (!_bandsLocked && fixedLeading + fixedTrailing > 0)
        {
            var budget = 32_000_000;
            // Check each edge independently: a true header can coexist with moving blank space below.
            if (fixedLeading > 0 && ExactAlignment(current, advance, 0, fixedTrailing, ref budget)) fixedLeading = 0;
            if (fixedTrailing > 0 && ExactAlignment(current, advance, fixedLeading, 0, ref budget)) fixedTrailing = 0;
            if (budget <= 0) return StitchResult.Unmatched;
            bodyLength = _frameLength - fixedLeading - fixedTrailing;
        }
        var start = _previousStart + advance;
        var leading = Math.Max(0, -start);
        var trailing = Math.Max(0, start + bodyLength - (Length - fixedLeading - fixedTrailing));
        var growth = leading + trailing;
        // Keep sub-threshold growth pending, but accept precise movement within covered content.
        if (growth > 0 && Math.Abs(advance) < 8) return StitchResult.Duplicate;
        if (growth > 0)
        {
            if (Frames >= 100 || Length + growth > 32700
                || (long)_crossLength * (Length + growth) > CaptureBackend.MaximumPixels)
                return StitchResult.LimitReached;
        }
        var strip = growth > 0 ? ExtractStrip(current, leading > 0 ? fixedLeading : _frameLength - fixedTrailing - trailing, growth) : null;
        if (!_bandsLocked) LockFixedBands(fixedLeading, fixedTrailing);
        if (growth > 0)
        {
            // Grow only the body; stationary chrome remains at the two output ends.
            if (leading > 0) _strips.Insert(_fixedLeading > 0 ? 1 : 0, (strip!, growth));
            else _strips.Insert(_strips.Count - (_fixedTrailing > 0 ? 1 : 0), (strip!, growth));
            if (_horizontal) Width += growth; else Height += growth;
            Frames++;
            _recoveryRows = null;
        }
        _previous = current;
        _previousStart = start + leading;
        LastAdvance = advance;
        return growth > 0 ? StitchResult.Added : StitchResult.Overlap;
    }

    private StitchResult Recover(byte[] current)
    {
        if (!_bandsLocked || Frames < 2) return StitchResult.Unmatched;
        var bodyLength = _frameLength - _fixedLeading - _fixedTrailing;
        var acceptedLength = Length - _fixedLeading - _fixedTrailing;
        // Search retained strips without allocating another full-resolution long image.
        if (_recoveryRows is null)
        {
            var rows = new ulong[acceptedLength]; var position = 0;
            foreach (var strip in _strips)
            {
                var first = Math.Max(0, _fixedLeading - position);
                var end = Math.Min(strip.Length, Length - _fixedTrailing - position);
                for (var row = first; row < end; row++) rows[position + row - _fixedLeading] = RowHash(strip.Pixels, strip.Length, row);
                position += strip.Length;
            }
            _recoveryRows = rows;
        }
        var pattern = new ulong[bodyLength]; var prefix = new int[bodyLength];
        for (var row = 0; row < bodyLength; row++) pattern[row] = RowHash(current, _frameLength, row + _fixedLeading);
        for (var row = 1; row < bodyLength; row++)
        {
            var matched = prefix[row - 1];
            while (matched > 0 && pattern[row] != pattern[matched]) matched = prefix[matched - 1];
            if (pattern[row] == pattern[matched]) matched++;
            prefix[row] = matched;
        }
        var budget = Math.Max(32_000_000L, 2L * bodyLength * _crossLength + 1); var candidates = 0; var found = -1; var length = 0;
        for (var row = 0; row < _recoveryRows.Length; row++)
        {
            while (length > 0 && _recoveryRows[row] != pattern[length]) length = prefix[length - 1];
            if (_recoveryRows[row] == pattern[length]) length++;
            if (length != bodyLength) continue;
            var start = row - bodyLength + 1; length = prefix[length - 1];
            if (++candidates > 128) return StitchResult.Unmatched;
            // Hashes only shortlist positions; exact RGB evidence must uniquely confirm one.
            if (MatchesAccepted(current, start, bodyLength, ref budget))
            {
                if (found >= 0) return StitchResult.Unmatched;
                found = start;
            }
            if (budget <= 0) return StitchResult.Unmatched;
        }
        if (found < 0) return StitchResult.Unmatched;
        LastAdvance = found - _previousStart;
        _previous = current; _previousStart = found;
        return StitchResult.Recovered;
    }

    private ulong RowHash(byte[] pixels, int length, int row)
    {
        ulong hash = 14695981039346656037UL;
        var samples = Math.Min(32, _crossLength);
        for (var sample = 0; sample < samples; sample++)
        {
            var cross = (int)((long)sample * (_crossLength - 1) / (samples - 1));
            var offset = (_horizontal ? cross * length + row : row * _crossLength + cross) * 4;
            for (var color = 0; color < 3; color++) hash = unchecked((hash ^ pixels[offset + color]) * 1099511628211UL);
        }
        return hash;
    }

    private bool MatchesAccepted(byte[] current, int start, int length, ref long budget)
    {
        var stripIndex = 0; var stripStart = 0;
        var position = start + _fixedLeading;
        for (var row = 0; row < length; row++, position++)
        {
            while (position >= stripStart + _strips[stripIndex].Length) stripStart += _strips[stripIndex++].Length;
            var strip = _strips[stripIndex]; var local = position - stripStart;
            for (var cross = 0; cross < _crossLength; cross++)
            {
                if (--budget <= 0) return false;
                var before = (_horizontal ? cross * strip.Length + local : local * _crossLength + cross) * 4;
                var after = (_horizontal ? cross * _frameLength + row + _fixedLeading : (row + _fixedLeading) * _crossLength + cross) * 4;
                for (var color = 0; color < 3; color++) if (strip.Pixels[before + color] != current[after + color]) return false;
            }
        }
        return true;
    }

    private (int Leading, int Trailing) StationaryBands(byte[] current)
    {
        var limit = _frameLength / 3;
        var leading = 0; var trailing = 0;
        while (leading <= limit && SameLine(current, leading)) leading++;
        while (trailing <= limit && SameLine(current, _frameLength - 1 - trailing)) trailing++;
        // Large stationary areas provide too little moving evidence to crop automatically.
        return leading > limit || trailing > limit || _frameLength - leading - trailing < 64 ? (0, 0) : (leading, trailing);
    }

    private bool SameLine(byte[] current, int along)
    {
        for (var cross = 0; cross < _crossLength; cross++)
        {
            var offset = (_horizontal ? cross * _frameWidth + along : along * _frameWidth + cross) * 4;
            for (var color = 0; color < 3; color++)
                if (_previous[offset + color] != current[offset + color]) return false;
        }
        return true;
    }

    private bool UniqueExactAdvance(byte[] current, int leading, int trailing, double[] scores, double best, int maximum, out int advance)
    {
        var budget = 8_000_000; var candidates = 0; int? exact = null;
        for (var shift = -maximum; shift <= maximum; shift++)
        {
            if (shift == 0 || scores[shift + maximum] > best + 1.5) continue;
            if (++candidates > 128) { advance = 0; return false; }
            if (ExactAlignment(current, shift, leading, trailing, ref budget))
            {
                if (exact is not null) { advance = 0; return false; }
                exact = shift;
            }
            if (budget <= 0) { advance = 0; return false; }
        }
        advance = exact ?? 0; return exact is not null;
    }

    private bool ExactAlignment(byte[] current, int advance, int leading, int trailing, ref int budget)
    {
        var overlap = _frameLength - leading - trailing - Math.Abs(advance);
        var previousOffset = leading + Math.Max(advance, 0); var currentOffset = leading + Math.Max(-advance, 0);
        for (var along = 0; along < overlap; along++)
            for (var cross = 0; cross < _crossLength; cross++)
            {
                if (--budget <= 0) return false;
                var before = (_horizontal ? cross * _frameWidth + along + previousOffset : (along + previousOffset) * _frameWidth + cross) * 4;
                var after = (_horizontal ? cross * _frameWidth + along + currentOffset : (along + currentOffset) * _frameWidth + cross) * 4;
                for (var color = 0; color < 3; color++) if (_previous[before + color] != current[after + color]) return false;
            }
        return true;
    }

    private bool FixedBandsMatch(byte[] current)
    {
        for (var row = 0; row < _fixedLeading; row++) if (!SameLine(current, row)) return false;
        for (var row = _frameLength - _fixedTrailing; row < _frameLength; row++) if (!SameLine(current, row)) return false;
        return true;
    }

    private void LockFixedBands(int leading, int trailing)
    {
        if (leading + trailing > 0)
        {
            // Allocate all replacements before touching the accepted strips.
            var prepared = new List<(byte[] Pixels, int Length)>(3);
            if (leading > 0) prepared.Add((ExtractStrip(_previous, 0, leading), leading));
            prepared.Add((ExtractStrip(_previous, leading, _frameLength - leading - trailing), _frameLength - leading - trailing));
            if (trailing > 0) prepared.Add((ExtractStrip(_previous, _frameLength - trailing, trailing), trailing));
            _strips.Clear(); _strips.AddRange(prepared);
        }
        _bandsLocked = true; _fixedLeading = leading; _fixedTrailing = trailing;
    }

    private byte[] ExtractStrip(byte[] pixels, int start, int length)
    {
        var strip = new byte[checked(_crossLength * length * 4)];
        if (_horizontal)
            for (var y = 0; y < _frameHeight; y++)
                Buffer.BlockCopy(pixels, (y * _frameWidth + start) * 4, strip, y * length * 4, length * 4);
        else Buffer.BlockCopy(pixels, start * _frameWidth * 4, strip, 0, strip.Length);
        return strip;
    }

    // Trims follow the scrolling axis: top/bottom vertically, left/right horizontally.
    public BitmapSource Flatten(int trimTop = 0, int trimBottom = 0)
    {
        if (trimTop < 0 || trimBottom < 0 || (long)trimTop + trimBottom >= Length)
            throw new ArgumentException("裁剪像素必须为非负整数，且沿滚动方向至少保留一像素。");
        var outputWidth = _horizontal ? Width - trimTop - trimBottom : Width;
        var outputHeight = _horizontal ? Height : Height - trimTop - trimBottom;
        var stride = checked(outputWidth * 4);
        var pixels = new byte[checked(stride * outputHeight)];
        var position = 0;
        // Copy only retained pixels; horizontal strips have their own row stride.
        foreach (var strip in _strips)
        {
            var first = Math.Max(position, trimTop);
            var end = Math.Min(position + strip.Length, Length - trimBottom);
            if (end > first)
            {
                if (_horizontal)
                    for (var y = 0; y < Height; y++)
                        Buffer.BlockCopy(strip.Pixels, (y * strip.Length + first - position) * 4,
                            pixels, y * stride + (first - trimTop) * 4, (end - first) * 4);
                else Buffer.BlockCopy(strip.Pixels, (first - position) * stride, pixels, (first - trimTop) * stride, (end - first) * stride);
            }
            position += strip.Length;
        }
        var result = BitmapSource.Create(outputWidth, outputHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze(); return result;
    }

    public BitmapSource CreatePreview(int maxWidth = 220, int maxHeight = 360)
    {
        if (maxWidth < 1 || maxHeight < 1) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        var scale = Math.Min(1, Math.Min((double)maxWidth / Width, (double)maxHeight / Height));
        var width = Math.Max(1, (int)(Width * scale));
        var height = Math.Max(1, (int)(Height * scale));
        var pixels = new byte[checked(width * height * 4)];
        var samples = _horizontal ? width : height;
        var stripIndices = new int[samples]; var localPositions = new int[samples];
        var stripIndex = 0; var stripStart = 0;
        // Resolve each output-axis sample once, without assembling the full-length image.
        for (var i = 0; i < samples; i++)
        {
            var position = (int)((long)i * Length / samples);
            while (position >= stripStart + _strips[stripIndex].Length)
            { stripStart += _strips[stripIndex].Length; stripIndex++; }
            stripIndices[i] = stripIndex; localPositions[i] = position - stripStart;
        }
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var axis = _horizontal ? x : y;
                var strip = _strips[stripIndices[axis]];
                var source = _horizontal
                    ? ((int)((long)y * Height / height) * strip.Length + localPositions[axis]) * 4
                    : (localPositions[axis] * Width + (int)((long)x * Width / width)) * 4;
                Buffer.BlockCopy(strip.Pixels, source, pixels, (y * width + x) * 4, 4);
            }
        var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        result.Freeze(); return result;
    }

    private double Difference(byte[] current, int advance, int fixedLeading = 0, int fixedTrailing = 0)
    {
        var overlap = _frameLength - fixedLeading - fixedTrailing - Math.Abs(advance);
        var previousOffset = fixedLeading + Math.Max(advance, 0);
        var currentOffset = fixedLeading + Math.Max(-advance, 0);
        var rows = Math.Min(48, overlap); var columns = Math.Min(48, _crossLength - 4);
        long error = 0; var samples = 0;
        for (var row = 0; row < rows; row++)
        {
            var along = (int)((long)row * (overlap - 1) / Math.Max(1, rows - 1));
            for (var column = 0; column < columns; column++)
            {
                var cross = 2 + (int)((long)column * (_crossLength - 5) / Math.Max(1, columns - 1));
                var before = (_horizontal ? cross * _frameWidth + along + previousOffset : (along + previousOffset) * _frameWidth + cross) * 4;
                var after = (_horizontal ? cross * _frameWidth + along + currentOffset : (along + currentOffset) * _frameWidth + cross) * 4;
                for (var c = 0; c < 3; c++) error += Math.Abs(_previous[before + c] - current[after + c]);
                samples += 3;
            }
        }
        return (double)error / Math.Max(1, samples);
    }

    private static byte[] Pixels(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[checked(image.PixelWidth * image.PixelHeight * 4)];
        converted.CopyPixels(pixels, image.PixelWidth * 4, 0); return pixels;
    }
}
