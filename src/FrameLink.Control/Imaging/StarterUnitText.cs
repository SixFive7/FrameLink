namespace FrameLink.Control.Imaging;

/// <summary>
/// The <c>fl-starter.service</c> text, so the Fleet Manager can put it in a generated image.
/// </summary>
/// <remarks>
/// <para>
/// <b>One file and no second copy.</b> The <c>EmbeddedResource</c> item in
/// <c>FrameLink.Control.csproj</c> points across at
/// <c>../FrameLink.Starter/Systemd/fl-starter.service</c>, which is the file itself rather than a
/// copy of it.
/// </para>
/// <para>
/// The agent's own unit is not here, and must not come back. An image holds nothing about how the
/// agent is started: the agent the frame fetches writes that itself (<c>fl-agent install</c>), so a
/// card made today still starts an agent whose unit changed next year.
/// </para>
/// <para>
/// The repository's <c>.gitattributes</c> declares <c>* text=auto eol=lf</c>, so the working-tree
/// copy is LF on every operating system and nothing here re-normalises it.
/// </para>
/// </remarks>
public static class StarterUnitText
{
    /// <summary>Logical name of the embedded unit.</summary>
    public const string ResourceName = "fl-starter.service";

    /// <summary>Reads the unit text out of this assembly.</summary>
    public static string Read()
    {
        using var stream = typeof(StarterUnitText).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"The embedded resource '{ResourceName}' is missing from this build. "
                + "FrameLink.Control.csproj links it from ../FrameLink.Starter/Systemd/.");

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
