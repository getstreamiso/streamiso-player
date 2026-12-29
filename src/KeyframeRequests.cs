namespace StreamIso.Player;

/// <summary>
/// Which of the browsers' requests for a keyframe to answer. A browser repeats its request until the keyframe is there,
/// and each answer starts the encoder again: on a bad network, answering all of them would only add to the traffic, and
/// the next keyframe is at most a second away anyway.
/// </summary>
sealed class KeyframeRequests
{
    static readonly TimeSpan OnItsWay = TimeSpan.FromMilliseconds(400); // the last keyframe may not have arrived yet

    // Two in any four seconds: one as it connects, and one when its decoder starts over right after.
    const int Most = 2;
    static readonly TimeSpan Window = TimeSpan.FromSeconds(4);

    readonly object gate = new();
    readonly Queue<TimeSpan> answered = new();
    TimeSpan sent = TimeSpan.MinValue / 2;

    /// <summary>An encoder started, for whatever reason: its first picture is a keyframe.</summary>
    public void Sent(TimeSpan now)
    {
        lock (gate)
        {
            sent = now;
        }
    }

    /// <summary>
    /// Whether whoever wants a keyframe can wait for the encoder's own next one, at most a second away: a new encoder
    /// gives one at once, but everyone else watching loses pictures while it starts. keyInterval: the settings' frames
    /// between two (0: one a second); rate: the pictures a second.
    /// </summary>
    public static bool CanWait(int connected, int keyInterval, int rate) => connected > 1 && keyInterval <= rate;

    /// <summary>A request arrived now: whether to answer it.</summary>
    public bool Take(TimeSpan now)
    {
        lock (gate)
        {
            while (answered.TryPeek(out var first) && now - first >= Window)
            {
                answered.Dequeue();
            }

            if (now - sent < OnItsWay || answered.Count >= Most)
            {
                return false;
            }

            answered.Enqueue(now);
            return true;
        }
    }
}
