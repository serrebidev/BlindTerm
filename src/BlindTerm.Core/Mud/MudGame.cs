using System.Text.Json.Serialization;

namespace BlindTerm.Core.Mud;

/// <summary>What a directory last knew about whether the host was answering.</summary>
public enum MudAvailability
{
    /// <summary>Nobody said. Not the same as "no".</summary>
    Unknown,

    Online,

    /// <summary>Not answering now, but recently enough that it is expected back.</summary>
    Offline,

    /// <summary>Not answering for so long that it is not coming back.</summary>
    Dead,
}

/// <summary>
/// One game in a MUD directory, in BlindTerm's own words rather than any one directory's.
///
/// Every directory names these things differently and half of them are missing from any given
/// listing, so the shape here is what BlindTerm needs to connect and what a person needs to
/// choose. Anything a source does not say is left empty rather than guessed, and the sentences
/// below leave out what is empty instead of reading "unknown" over and over.
///
/// Two sources fill this in and they are good at different halves. MUDVerse knows what a game
/// is -- its address, its blurb, its genre, what players think of it. MUDStats has watched
/// them for twenty years and knows how busy they actually are, which is the half nobody else
/// publishes. A merged entry carries both.
/// </summary>
public sealed record MudGame
{
    /// <summary>Which directory this came from, so two sources can be told apart in a list.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>That directory's own identifier, for fetching the rest of it later.</summary>
    public string SourceId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    /// <summary>The short blurb a directory prints under the name.</summary>
    public string Intro { get; init; } = string.Empty;

    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public int? TlsPort { get; init; }

    public string Genre { get; init; } = string.Empty;
    public string GameType { get; init; } = string.Empty;
    public string Roleplaying { get; init; } = string.Empty;

    /// <summary>The server software, when a source names it: "PennMUSH 1.8.8p0", "Diku".</summary>
    public string Codebase { get; init; } = string.Empty;

    /// <summary>Players seen the last time the directory looked. Null when it has never seen.</summary>
    public int? PlayersOnline { get; init; }

    /// <summary>
    /// Whether that count is the directory's estimate rather than a number the game reported.
    /// Said out loud, because "about six hundred" and "six hundred" are different claims.
    /// </summary>
    public bool PlayersEstimated { get; init; }

    /// <summary>Whether the directory has actually reached the host recently.</summary>
    public bool ConfirmedOnline { get; init; }

    public MudAvailability Availability { get; init; }

    /// <summary>
    /// Players averaged over the last thirty days, where a source watches for that.
    ///
    /// The most useful number here and the one hardest to come by. A count taken now says
    /// whether a game is busy at this hour in this timezone; an average over a month says
    /// whether it is a game with people in it.
    /// </summary>
    public int? AveragePlayers { get; init; }

    /// <summary>The busiest and quietest that month got.</summary>
    public int? PeakPlayers { get; init; }
    public int? MinimumPlayers { get; init; }

    /// <summary>Which way the month went, as a percentage. Negative is downwards.</summary>
    public int? TrendPercent { get; init; }

    /// <summary>The year it opened, where a source has kept that.</summary>
    public int? YearOpened { get; init; }

    /// <summary>How many rooms and objects the world holds, where a source counts them.</summary>
    public int? DatabaseSize { get; init; }

    /// <summary>Whether playing it costs money. Worth knowing before connecting, not after.</summary>
    public bool PayToPlay { get; init; }

    public double? Rating { get; init; }
    public int ReviewCount { get; init; }
    public int MonthlyVotes { get; init; }
    public int? Rank { get; init; }

    /// <summary>
    /// The game's own site. This and the two pages below are opened through Windows, so only a
    /// web address is ever kept: anybody can fill in a directory's form, and a path to a
    /// program in that field would be run.
    /// </summary>
    public string Website { get; init => field = WebAddress(value); } = string.Empty;

    /// <summary>The directory's own page for this game.</summary>
    public string ListingUrl { get; init => field = WebAddress(value); } = string.Empty;

    /// <summary>Where the activity figures came from, when that is not <see cref="Source"/>.</summary>
    public string StatisticsSource { get; init; } = string.Empty;

    /// <summary>That source's page for this game.</summary>
    public string StatisticsUrl { get; init => field = WebAddress(value); } = string.Empty;

    public DateTimeOffset? Updated { get; init; }

    /// <summary>When the directory first listed it. What "newest" means.</summary>
    public DateTimeOffset? Listed { get; init; }

    /// <summary>The last time the directory actually reached the host.</summary>
    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>
    /// Whether BlindTerm could open this. A web-only listing has no host, and offering to
    /// connect to one would fail in a way that looks like BlindTerm's fault.
    /// </summary>
    /// <remarks>
    /// Asks whether the host is empty rather than how long it is, because a listing read from
    /// a published file can carry a null where the word was: JSON writes one, and the
    /// initializer above only fills in a key that is absent.
    ///
    /// It also asks whether the host is one word. The Mud Connector's Big List has a row whose
    /// telnet link carries a stray number inside the address -- "216.136.9.8 126" on port 1260
    /// -- and nothing else would have noticed: the host is not empty, so it was published, and
    /// offered in the browser, and dialling it can only fail with a name that does not resolve.
    /// A host name is one word, so a space in it means this is not one.
    ///
    /// And a public host has a dot in it, or colons when it is an IPv6 number. MUDVerse lists
    /// one game at "Formsmatter", which no name server can answer for.
    /// </remarks>
    [JsonIgnore]
    public bool CanConnect
        => !string.IsNullOrEmpty(Host)
           && Port is >= 1 and <= 65535
           && !Host.Any(char.IsWhiteSpace)
           && (Host.Contains('.') || Host.Contains(':'));

    /// <summary>
    /// Whether anything has reached this host lately.
    ///
    /// Deliberately generous: a directory that failed to connect once is not evidence a MUD is
    /// gone, and one that answered without publishing a player count is still answering. Only
    /// the sources' own verdicts count here, never a missing number.
    /// </summary>
    [JsonIgnore]
    public bool IsAnswering
        => Availability != MudAvailability.Dead
           && (ConfirmedOnline || Availability == MudAvailability.Online);

    /// <summary>"host:port", the form the connect dialog and the recent list both use.</summary>
    [JsonIgnore]
    public string Address => CanConnect ? Net.TelnetAddress.Format(Host, Port) : string.Empty;

    /// <summary>
    /// The single line a results list reads out.
    ///
    /// A list is arrowed through, one item spoken per keypress, so this has to carry enough to
    /// pass over a game without opening it and no more than that. Name first, because that is
    /// what is being looked for; players next, because that is what "is this worth joining"
    /// mostly comes down to.
    ///
    /// The thirty-day average is only said when there is no live count to say, which is
    /// exactly when it is the only thing worth hearing. Adding it to every row would double
    /// the length of every row to repeat what the live count already said.
    /// </summary>
    [JsonIgnore]
    public string Summary
    {
        get
        {
            var parts = new List<string> { Name };

            if (PlayersOnline is int players)
                parts.Add(PlayersEstimated
                    ? $"about {players} {(players == 1 ? "player" : "players")}"
                    : players == 1 ? "1 player" : $"{players} players");
            else if (AveragePlayers is int average)
                parts.Add($"usually {average}");
            else if (Availability == MudAvailability.Dead) parts.Add("long gone");
            else if (!ConfirmedOnline) parts.Add("not answering");

            if (Availability == MudAvailability.Offline) parts.Add("down just now");
            if (Genre.Length > 0) parts.Add(Genre);
            if (PayToPlay) parts.Add("pay to play");
            if (Rating is double rating && ReviewCount > 0)
                parts.Add($"rated {rating:0.#} from {Count(ReviewCount, "review")}");
            if (!CanConnect) parts.Add("web only");
            return string.Join(". ", parts) + ".";
        }
    }

    /// <summary>
    /// The whole entry, as lines to arrow down through.
    ///
    /// Separate from <see cref="Summary"/> because these are different jobs: one is skimmed at
    /// speed, the other is read once the skimming has stopped.
    /// </summary>
    [JsonIgnore]
    public string Details
    {
        get
        {
            var lines = new List<string> { Name };
            lines.Add(CanConnect
                ? TlsPort is int tls
                    ? $"{Host}, port {Port}, or port {tls} with TLS."
                    : $"{Host}, port {Port}."
                : "No telnet address. This one is played in a web browser.");

            lines.Add(Now());
            if (Activity() is string activity) lines.Add(activity);

            var what = new List<string>();
            if (Genre.Length > 0) what.Add(Genre);
            if (GameType.Length > 0) what.Add(GameType);
            if (Codebase.Length > 0) what.Add("running " + Codebase);
            if (Roleplaying.Length > 0) what.Add(Roleplaying);
            if (PayToPlay) what.Add("Pay to play");
            if (what.Count > 0) lines.Add(string.Join(". ", what) + ".");

            var history = new List<string>();
            if (YearOpened is int year) history.Add($"Opened in {year}");
            if (DatabaseSize is int size) history.Add($"{size:N0} rooms and objects");
            if (history.Count > 0) lines.Add(string.Join(". ", history) + ".");

            if (Rating is double rating && ReviewCount > 0)
                lines.Add($"Rated {rating:0.#} out of 5 from {Count(ReviewCount, "review")}.");
            // A rank is only a rank while something is counting. The Mud Connector's has not
            // moved since 2021 -- the reader that takes it says so itself -- and it publishes
            // no votes with it, so this line was saying "Ranked 312 this month, on 0 votes"
            // about five hundred and sixty-eight of the listings: a claim about this month
            // that nothing in the data supports, read out as fact to somebody deciding where
            // to spend an evening.
            if (Rank is int rank && MonthlyVotes > 0)
                lines.Add($"Ranked {rank} this month, on {Count(MonthlyVotes, "vote")}.");
            else if (MonthlyVotes > 0) lines.Add($"{Count(MonthlyVotes, "vote")} this month.");

            if (Website.Length > 0) lines.Add("Website: " + Website);
            if (ListingUrl.Length > 0) lines.Add($"Listed at {Source}: {ListingUrl}");
            if (StatisticsUrl.Length > 0 && StatisticsSource.Length > 0)
                lines.Add($"Statistics from {StatisticsSource}: {StatisticsUrl}");
            if (Updated is DateTimeOffset updated)
                lines.Add("Listing updated " + updated.ToLocalTime().ToString("d MMMM yyyy"));

            if (Intro.Length > 0)
            {
                lines.Add(string.Empty);
                lines.Add(Intro);
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    private string Now()
    {
        if (PlayersOnline is not int players)
        {
            return Availability switch
            {
                MudAvailability.Dead => "Long gone. Nothing has answered here in years.",
                MudAvailability.Offline => "Not answering just now.",
                _ when ConfirmedOnline => "Online. The player count is not published.",
                _ => "The directory has not reached this host recently.",
            };
        }

        string counted = PlayersEstimated
            ? $"About {players} {(players == 1 ? "player" : "players")}"
            : players == 1 ? "1 player" : $"{players} players";
        return Availability switch
        {
            MudAvailability.Offline => $"{counted} when it was last reachable; it is down just now.",
            MudAvailability.Dead => $"{counted} the last time anything answered, years ago.",
            _ => counted + " online.",
        };
    }

    /// <summary>
    /// The month in one sentence, or nothing when no source has been watching.
    ///
    /// This is what MUDStats brings that nothing else does. A game with four people on it
    /// right now reads very differently once you know whether that is a quiet Tuesday or the
    /// whole population.
    /// </summary>
    private string? Activity()
    {
        if (AveragePlayers is not int average && PeakPlayers is null) return null;

        var said = new List<string>();
        if (AveragePlayers is int mean) said.Add($"{mean} on average over thirty days");
        if (PeakPlayers is int peak)
            said.Add(MinimumPlayers is int least ? $"between {least} and {peak}" : $"peaking at {peak}");
        if (TrendPercent is int trend && trend != 0)
            said.Add(trend > 0 ? $"up {trend} percent this month" : $"down {-trend} percent this month");

        return char.ToUpperInvariant(said[0][0]) + string.Join(", ", said)[1..] + ".";
    }

    private static string Count(int howMany, string noun)
        => howMany == 1 ? $"1 {noun}" : $"{howMany} {noun}s";

    /// <summary>
    /// The same listing with every word that arrived as a null left out instead.
    ///
    /// Applied to listings read from a published file, where a field can be explicitly null
    /// and the initializers above do nothing about it. Nothing downstream should have to ask
    /// whether a field it reads with <c>.Length</c> is there, and a missing genre is not
    /// worth an exception on a list somebody is only arrowing through.
    /// </summary>
    public MudGame Tidy() => this with
    {
        Source = Source ?? string.Empty,
        SourceId = SourceId ?? string.Empty,
        Name = Name ?? string.Empty,
        Intro = Intro ?? string.Empty,
        Host = Host ?? string.Empty,
        Genre = Genre ?? string.Empty,
        GameType = GameType ?? string.Empty,
        Roleplaying = Roleplaying ?? string.Empty,
        Codebase = Codebase ?? string.Empty,
        StatisticsSource = StatisticsSource ?? string.Empty,
    };

    /// <summary>
    /// The web address in what a directory wrote, or nothing when there is none.
    ///
    /// "http://mud.hexonyx.com (Needs updating)" is a directory annotating itself in the place
    /// a reader is going to be asked to open, and no address contains a space -- so what comes
    /// before the first one is the address and the rest never was part of it. The Mud Connector
    /// puts "http://" before addresses that already have one, and some listings have none.
    /// </summary>
    private static string WebAddress(string? written)
    {
        string url = (written ?? string.Empty)
            .Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (IsWeb(url) && IsWeb(url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..]))
            url = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];

        bool complete = IsWeb(url);
        if (!complete) url = "http://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) || parsed.Host.Length == 0) return string.Empty;
        // Without a scheme it has to look like a site: "none", "C:\x.exe" and "mailto:" do not.
        return complete || (parsed.Host.Contains('.') && parsed.UserInfo.Length == 0) ? url : string.Empty;
    }

    private static bool IsWeb(string url)
        => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
