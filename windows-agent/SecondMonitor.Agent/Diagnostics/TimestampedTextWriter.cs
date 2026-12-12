using System.Text;

namespace SecondMonitor.Agent.Diagnostics;

/// <summary>
/// Prefixa cada linha com a hora local (HH:mm:ss.fff). O painel mostra o
/// stdout/stderr do agente; sem a hora era impossível saber em que momento da
/// sessão o DXGI parou ou caiu, e casar isso com as métricas por segundo.
/// </summary>
public sealed class TimestampedTextWriter : TextWriter
{
    private readonly TextWriter _inner;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private bool _atLineStart = true;

    public TimestampedTextWriter(TextWriter inner, Func<DateTime>? clock = null)
    {
        _inner = inner;
        _clock = clock ?? (() => DateTime.Now);
    }

    public override Encoding Encoding => _inner.Encoding;

    public override void Write(char value)
    {
        lock (_gate)
        {
            WritePrefixIfNeeded();
            _inner.Write(value);
            _atLineStart = value == '\n';
        }
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        lock (_gate)
        {
            int start = 0;
            while (start < value.Length)
            {
                WritePrefixIfNeeded();
                int newline = value.IndexOf('\n', start);
                if (newline < 0)
                {
                    _inner.Write(value.AsSpan(start));
                    _atLineStart = false;
                    return;
                }

                _inner.Write(value.AsSpan(start, newline - start + 1));
                _atLineStart = true;
                start = newline + 1;
            }
        }
    }

    public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

    public override void Write(ReadOnlySpan<char> buffer) => Write(new string(buffer));

    public override void WriteLine() => Write(NewLine);

    public override void WriteLine(string? value) => Write((value ?? string.Empty) + NewLine);

    public override void WriteLine(ReadOnlySpan<char> buffer) => Write(new string(buffer) + NewLine);

    public override void Flush()
    {
        lock (_gate)
        {
            _inner.Flush();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void WritePrefixIfNeeded()
    {
        if (_atLineStart)
        {
            _inner.Write(_clock().ToString("HH:mm:ss.fff "));
            _atLineStart = false;
        }
    }
}
