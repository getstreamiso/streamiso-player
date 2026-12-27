// Quality that follows the network: the viewers' browsers report, in their RTCP receiver reports, the share of
// packets lost. Losses lower this session's bit rate (the encoder starts again: a hiccup under a second); a clean
// network for a while brings it back up, step by step, to the settings' own.
namespace StreamIso.Player;

sealed class Adapt
{
    public const int Floor = 500;               // kbit/s: never below
    const double Lossy = 0.05, Clean = 0.01;    // the share of packets lost
    const double Down = 0.7, Up = 1.3;
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(4), Recover = TimeSpan.FromSeconds(20);

    readonly object gate = new();
    int cap;            // kbit/s, 0: none
    int lossyReports;
    DateTime lastChange = DateTime.MinValue, cleanSince = DateTime.MinValue, lastReport = DateTime.MinValue;

    /// <summary>The most kbit/s the network takes now (0: no limit of its own).</summary>
    public int Cap
    {
        get { lock (gate) return cap; }
    }

    /// <summary>
    /// A report of lost packets (the worst viewer's share, 0 to 1) while the encoder sends current kbit/s, of the
    /// full kbit/s it would send with no network limit. Gives the new limit when it changed, else null.
    /// </summary>
    public int? Report(double lost, int current, int full, DateTime now)
    {
        lock (gate)
        {
            // no reports for a while (nobody watching, a browser in the background) say nothing of the network
            if (now - lastReport > TimeSpan.FromSeconds(10))
            {
                cleanSince = now;
            }

            lastReport = now;
            if (lost >= Lossy)
            {
                cleanSince = now;
                if (++lossyReports < 2 || now - lastChange < Settle || current <= Floor) return null;
                lossyReports = 0;
                var lower = Math.Max(Floor, (int)Math.Round(current * Down));
                if (lower >= current) return null;
                cap = lower;
                lastChange = now;
                return cap;
            }

            lossyReports = 0;
            if (lost >= Clean)
            {
                cleanSince = now;
                return null;
            }

            if (cap == 0 || now - cleanSince < Recover || now - lastChange < Recover) return null;
            var higher = (int)Math.Round(cap * Up);
            cap = higher >= full ? 0 : higher;
            lastChange = now;
            cleanSince = now;
            return cap;
        }
    }

    /// <summary>Forgets the network's limit (nobody watching any more).</summary>
    public void Reset()
    {
        lock (gate)
        {
            cap = 0;
            lossyReports = 0;
            lastChange = cleanSince = lastReport = DateTime.MinValue;
        }
    }
}
