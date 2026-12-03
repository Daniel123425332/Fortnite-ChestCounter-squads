namespace ChestCounter;

/// <summary>Size and opacity choices of the overlay window (percent), offered in the settings.</summary>
public static class OverlayAppearance
{
    public static readonly int[] Sizes = { 70, 80, 90, 100, 115, 130, 150, 175 };

    /// <summary>Below 30 % the numbers can no longer be read.</summary>
    public static readonly int[] Opacities = { 100, 90, 80, 70, 60, 50, 40, 30 };

    public static int ClampSize(int percent) => Math.Clamp(percent, Sizes[0], Sizes[^1]);
    public static int ClampOpacity(int percent) => Math.Clamp(percent, Opacities[^1], 100);

    /// <summary>Next value of the list, back to the first one after the last (or for a value edited by hand).</summary>
    public static int Next(int[] values, int current) => values[(Array.IndexOf(values, current) + 1) % values.Length];
}

/// <summary>Builds what the overlays (window and OBS page) show from the saved matches and the match in progress.</summary>
public static class OverlayModel
{
    /// <summary>Caption of the right counter between two matches (also used to keep the overlay width stable).</summary>
    public static string LastMatchCaption => L.T("dernière partie", "last match", "última partida");

    /// <param name="live">Figures of the match in progress, when the replay could be read (null otherwise).</param>
    /// <param name="inProgress">A match is being recorded (even if its figures are not readable yet).</param>
    /// <param name="showSquad">Show the squad total seen in the player's own replays (when the counter is in no squad).</param>
    /// <param name="squadHeadline">In a squad (with at least one squadmate): the squad total is the big number.</param>
    public static OverlayView Build(TrackerData d, MatchRecord? live, bool inProgress, bool showSquad = true, bool squadHeadline = true)
    {
        var liveChests = live?.ChestsOpened ?? 0;
        var liveTreasures = live?.TreasureFinds.Count ?? 0;

        var mine = d.TotalChests + liveChests;
        var synced = SquadStats.For(d);
        var headline = synced != null && synced.Mates > 0 && squadHeadline;

        // The big number: the player's total, or the squad's. The other one gets a row of its own.
        string total, totalCaption;
        string? extra = null, extraLabel = null;
        if (headline)
        {
            total = L.N(synced!.Total + liveChests);
            totalCaption = SquadLabel.ToLower(L.Culture);
            extra = L.N(mine);
            extraLabel = MineLabel;
        }
        else
        {
            total = L.N(mine);
            totalCaption = "total";
            if (synced != null && synced.Mates > 0)
            {
                // Synced squad: the squadmates' own counts (replaces the estimate from the player's replays).
                extra = L.N(synced.Total);
                extraLabel = SquadLabel;
            }
            else
            {
                // Squad total seen in the player's replays: only once a teammate's chest has been counted (never solo).
                var team = d.TeamChests + (live?.TeamChestsOpened ?? 0);
                if (showSquad && team > 0)
                {
                    extra = L.N(mine + team);
                    extraLabel = SquadLabel;
                }
            }
        }

        var session = d.Matches.Where(ReportWriter.IsThisSession).ToList();
        var sessionChests = L.N(session.Sum(m => m.ChestsOpened) + liveChests);
        var rows = new List<OverlayRow>();

        // Session: chests, then small grey "n parties · moy. x · y/min" (finished matches of this session).
        string? sessionDetail = null;
        if (session.Count > 0)
        {
            var avg = (double)session.Sum(m => m.ChestsOpened) / session.Count;
            var avgText = Math.Round(avg, MidpointRounding.AwayFromZero).ToString("0", L.Culture);
            sessionDetail = $"{L.Count(session.Count, "partie", "parties", "match", "matches", "partida", "partidas")} · {L.T("moy.", "avg.", "media")} {avgText}";
            if (Pace.Of(session) is double sessionPace)
            {
                sessionDetail += $" · {Pace.Text(sessionPace)}/min";
            }
        }
        rows.Add(new OverlayRow(L.T("Session", "Session", "Sesión"), L.Count(session.Sum(m => m.ChestsOpened) + liveChests, "coffre", "chest", "cofre"), Detail: sessionDetail));

        // Last finished match: its chests, and its pace (chests per minute played).
        var last = d.Matches.OrderByDescending(m => m.MatchStartUtc ?? m.AnalyzedAtUtc).FirstOrDefault();
        var pace = last?.ChestsPerMinute is double p ? Pace.Text(p) : null;
        if (last != null)
        {
            rows.Add(new OverlayRow(L.T("Dernière", "Last", "Última"), L.Count(last.ChestsOpened, "coffre", "chest", "cofre"), Detail: pace != null ? $"{pace}/min" : null));
        }

        var treasures = d.Matches.Sum(m => m.TreasureFinds.Count) + liveTreasures;
        if (extra != null)
        {
            rows.Add(new OverlayRow(extraLabel!, $"{extra} {L.T("coffres", "chests", "cofres")}"));
        }
        rows.Add(new OverlayRow(L.T("Trésors", "Treasures", "Tesoros"), $"★ {L.N(treasures)}", Treasure: true));

        var lastText = last != null ? L.N(last.ChestsOpened) : null;
        // Right counter: the match in progress when readable, "…" while it cannot be read yet, else the last match.
        if (live != null)
        {
            return new OverlayView(total, L.N(live.ChestsOpened), L.T("partie en cours", "current match", "partida actual"), true, L.T("● EN DIRECT", "● LIVE", "● EN DIRECTO"), rows, L.N(treasures), sessionChests, lastText, extra, totalCaption, extraLabel, pace);
        }
        if (inProgress)
        {
            return new OverlayView(total, "…", L.T("en cours", "in progress", "en curso"), true, L.T("● PARTIE EN COURS", "● MATCH IN PROGRESS", "● PARTIDA EN CURSO"), rows, L.N(treasures), sessionChests, lastText, extra, totalCaption, extraLabel, pace);
        }
        return new OverlayView(total, lastText, LastMatchCaption, false, null, rows, L.N(treasures), sessionChests, lastText, extra, totalCaption, extraLabel, pace);
    }

    /// <summary>Label of the player's own total, when the squad total is the big number.</summary>
    public static string MineLabel => L.T("Toi", "You", "Tú");

    /// <summary>Label of the squad total (the player + every teammate, duo, trio or squad).</summary>
    public static string SquadLabel => L.T("Équipe", "Squad", "Equipo");
}
