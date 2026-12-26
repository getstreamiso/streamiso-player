namespace StreamIso.Player;

/// <summary>
/// The UDP ports of RTC_PORTS, one for each viewer of any session: the sessions take them from here, in turn,
/// and give them back when the viewer leaves.
/// </summary>
sealed class RtcPorts
{
    readonly object gate = new();
    readonly HashSet<int> used = [];
    readonly int first, last;
    int next;

    public RtcPorts(int first, int last)
    {
        this.first = first + first % 2; // SIPSorcery binds RTP to an even port only
        this.last = last;
        next = this.first;
    }

    public int Take()
    {
        lock (gate)
        {
            for (var i = 0; i <= last - first; i += 2)
            {
                var port = next;
                next = port + 2 > last ? first : port + 2;
                if (used.Add(port))
                {
                    return port;
                }
            }

            throw new InvalidOperationException("every port of RTC_PORTS is taken");
        }
    }

    public void Release(int port)
    {
        lock (gate)
        {
            used.Remove(port);
        }
    }
}
