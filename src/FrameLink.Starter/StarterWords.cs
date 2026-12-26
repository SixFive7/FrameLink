namespace FrameLink.Starter;

/// <summary>Something that went wrong, for the two people who read about it.</summary>
/// <param name="Sentence">For whoever stands in front of the frame.</param>
/// <param name="Detail">For whoever reads the journal.</param>
public sealed record Trouble(string Sentence, string Detail);

/// <summary>
/// Everything this program can say on the screen, in one place.
/// </summary>
/// <remarks>
/// Written for a household: what the frame is doing, whether somebody has to do something, and that
/// it goes on by itself. Plain ASCII, because the text console of a stock card has few other letters.
/// </remarks>
public static class StarterWords
{
    private const string TellSomebody = "Please tell the person who set up this frame.";

    /// <summary>Nothing on the card or on the network says where the Fleet Manager is.</summary>
    public const string NoAddress =
        "This frame does not know which Fleet Manager it belongs to, so it cannot fetch its software. "
        + TellSomebody;

    /// <summary>The software is on the card and does not run.</summary>
    public const string DoesNotStart =
        "This frame has its software, but the software does not start. The frame keeps asking its "
        + "Fleet Manager for a repaired version. " + TellSomebody;

    /// <summary>The card would not take the file.</summary>
    public const string CannotSave =
        "This frame cannot save its software on its memory card. The card may be full or worn out. "
        + "The frame keeps trying. " + TellSomebody;

    /// <summary>Something nobody thought of.</summary>
    public const string Unexpected =
        "This frame ran into something it did not expect while it was getting its software ready. "
        + "It keeps trying by itself. " + TellSomebody;

    /// <summary>The download is under way.</summary>
    public static string Fetching(Uri server) =>
        $"This frame is fetching its software from {Name(server)}. This can take a few minutes. "
        + "Please leave the frame switched on.";

    /// <summary>The Fleet Manager could not be reached.</summary>
    public static string NoAnswer(Uri server) =>
        $"This frame cannot reach its Fleet Manager at {Name(server)}. Please check that the frame has "
        + "internet. It keeps trying, and goes on by itself as soon as there is an answer.";

    /// <summary>The Fleet Manager answered and has nothing this frame can run.</summary>
    public static string NothingToFetch(Uri server) =>
        $"This frame reached its Fleet Manager at {Name(server)}, but there is no software for this "
        + "frame there yet. The frame keeps asking. " + TellSomebody;

    /// <summary>What arrived is not what was promised, so it was thrown away.</summary>
    public static string ArrivedDamaged(Uri server) =>
        $"The software from {Name(server)} did not arrive whole, so this frame did not use it. "
        + "It fetches it again by itself.";

    private static string Name(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.Authority;
    }
}
