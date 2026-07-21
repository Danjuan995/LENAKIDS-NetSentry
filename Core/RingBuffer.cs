namespace NetSentry.Core;

/// <summary>固定容量的每秒速率采样环形缓冲（默认 1800 秒 = 30 分钟）。</summary>
public sealed class RingBuffer
{
    private readonly float[] _up;
    private readonly float[] _down;
    private int _next;
    private int _count;

    public RingBuffer(int capacity = 1800)
    {
        _up = new float[capacity];
        _down = new float[capacity];
    }

    public int Capacity => _up.Length;

    public void Push(double up, double down)
    {
        _up[_next] = (float)up;
        _down[_next] = (float)down;
        _next = (_next + 1) % _up.Length;
        if (_count < _up.Length) _count++;
    }

    /// <summary>按时间先后顺序导出（旧→新）。</summary>
    public (double[] Up, double[] Down) Snapshot()
    {
        var up = new double[_count];
        var down = new double[_count];
        int start = (_next - _count + _up.Length) % _up.Length;
        for (int i = 0; i < _count; i++)
        {
            int j = (start + i) % _up.Length;
            up[i] = _up[j];
            down[i] = _down[j];
        }
        return (up, down);
    }
}
