namespace Hako.Core.Instances;

/// <summary>Reports the copied share of a known byte total from 0 to 1, at most once per percent.</summary>
internal sealed class CopyProgress(IProgress<double> progress, long totalBytes)
{
    private long _copied;
    private int _percent = -1;

    public void Add(long bytes)
    {
        _copied += bytes;
        if (totalBytes <= 0) return;
        // A file may grow while it is read; the copy itself detects that change.
        var percent = (int)Math.Min(100, _copied * 100 / totalBytes);
        if (percent == _percent) return;
        _percent = percent;
        progress.Report(percent / 100d);
    }
}
