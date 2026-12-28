using System.Buffers.Binary;

namespace Alynt.Desktop.Services;

/// <summary>48 kHz mono. Hold a small reorder window, never clear a live stream on a burst.</summary>
internal sealed class MicPlayout
{
    private const int Samples = 480;
    private const int Capacity = 16;
    private const int Fade = 96;
    private readonly object _gate = new();
    private readonly short[,] _data = new short[Capacity, Samples];
    private readonly int[] _sequence = new int[Capacity];
    private readonly bool[] _ready = new bool[Capacity];
    private readonly short[] _frame = new short[Samples];
    private int _expected, _newest, _offset = Samples, _last, _empty;
    private bool _muted;
    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            if (_muted == muted) return;
            _muted = muted;
            ClearBuffer();
        }
    }

    private bool _initialized, _playing, _smooth = true;
    public long Missing { get; private set; }
    public long Skipped { get; private set; }
    public long Late { get; private set; }
    private static int Slot(int id) => (int)((uint)id % Capacity);

    public void Add(int sequence, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length != Samples * 2) return;
        lock (_gate)
        {
            if (_muted) return;
            if (!_initialized)
            {
                _expected = _newest = sequence;
                _initialized = true;
            }
            if (unchecked(sequence - _expected) < 0)
            {
                if (!_playing && unchecked(_newest - sequence) < 3) _expected = sequence;
                else { Late++; return; }
            }
            if (unchecked(sequence - _newest) > 0) _newest = sequence;
            int slot = Slot(sequence);
            if (_ready[slot] && _sequence[slot] == sequence) return;
            for (int i = 0; i < Samples; i++)
                _data[slot, i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i*2)..]);
            _sequence[slot] = sequence;
            _ready[slot] = true;
        }
    }

    private bool Next()
    {
        int ahead = unchecked(_newest - _expected);
        if (!_initialized || (!_playing && ahead < 2)) return false;
        _playing = true;
        if (ahead >= 6)
        {
            Skipped += ahead - 2;
            _expected = unchecked(_newest - 2);
            _smooth = true;
        }
        var slot = Slot(_expected);
        bool valid = _ready[slot] && _sequence[slot] == _expected;
        if (valid)
        {
            for (int i = 0; i < Samples; i++) _frame[i] = _data[slot, i];
            _ready[slot] = false;
            _empty = 0;
        }
        else
        {
            Missing++;
            _empty++;
            // Decay one previous block, then fade back into the next valid packet.
            for (int i = 0; i < Samples; i++)
                _frame[i] = (short)(_frame[i] * (Samples-1-i) / Samples);
        }
        if (_smooth || !valid)
        {
            for (int i = 0; i < Fade; i++)
                _frame[i] = (short)((_last * (Fade - 1 - i) + _frame[i] * (i+1)) / Fade);
        }
        _smooth = !valid;
        _expected = unchecked(_expected + 1);
        _offset = 0;
        if (_empty >= 2 && ahead < 0)
        {
            _playing = _initialized = false;
            _empty = 0;
            Array.Clear(_ready);
        }
        return true;
    }

    public int Read(Span<byte> dst)
    {
        lock (_gate)
        {
            if (_muted) { dst.Clear(); return dst.Length; }
            int i = 0;
            while (i+1 < dst.Length)
            {
                if (_offset == Samples && !Next()) break;
                var sample = _frame[_offset++];
                _last = sample;
                BinaryPrimitives.WriteInt16LittleEndian(dst[i..],sample);
                i += 2;
            }
            dst[i..].Clear();
            return dst.Length;
        }
    }

    public void ClearBuffer()
    {
        lock (_gate)
        {
            _playing = _initialized = false;
            _smooth = true;
            _last = _empty = 0;
            _offset = Samples;
            Array.Clear(_ready);
            Array.Clear(_frame);
        }
    }
}
