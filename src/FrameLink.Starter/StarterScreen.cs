using System.Text;

namespace FrameLink.Starter;

/// <summary>Shows one sentence to whoever stands in front of the frame.</summary>
public interface IStarterScreen
{
    /// <summary>Replaces what is on the screen with <paramref name="sentence"/>.</summary>
    /// <param name="sentence">What to say.</param>
    /// <param name="toTheFront">Whether the panel must show it now, whatever it shows at the moment.</param>
    void Show(string sentence, bool toTheFront);
}

/// <summary>
/// Writes the sentence on the text console the agent also uses, and brings that console to the front.
/// </summary>
/// <remarks>
/// <para>
/// <b>Terminal eight, because it is the agent's.</b> The starter only speaks while no agent runs, so
/// the two never share it. A terminal of its own would lock the agent out: the agent leaves the panel
/// alone whenever anything but its own terminal or the product's is in front, taking it for a person
/// who is logged in there. The login prompt on terminal one is left as it is.
/// </para>
/// <para>
/// <b>One write and no system calls.</b> <c>ESC [ 12 ; n ]</c> is the kernel console's own sequence for
/// bringing terminal n to the front (<c>console_codes(4)</c>). It is sent only with a new sentence, so
/// somebody who switches to another terminal to log in is not pulled back when the same one is painted
/// again.
/// </para>
/// <para>
/// The device is opened for each sentence and closed again, and a console that is not there or takes
/// no bytes is no reason to stop: the journal has the same sentence.
/// </para>
/// </remarks>
public sealed class ConsoleScreen : IStarterScreen
{
    /// <summary>The text console the sentence is written on.</summary>
    public const string DefaultPath = "/dev/tty8";

    private const string ToTheFront = "\e[12;8]";

    // Colours off, screen empty, cursor to the top left.
    private const string Clear = "\e[0m\e[2J\e[H";
    private const int Width = 76;

    private readonly string _path;

    /// <summary>Creates a screen that writes to <paramref name="path"/>.</summary>
    public ConsoleScreen(string path = DefaultPath) => _path = path;

    /// <inheritdoc/>
    public void Show(string sentence, bool toTheFront)
    {
        try
        {
            using var console = new FileStream(
                _path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            console.Write(Encoding.ASCII.GetBytes(Compose(sentence, toTheFront)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // No screen to write on.
        }
    }

    /// <summary>The bytes for one sentence, broken between words so a narrow console reads well.</summary>
    public static string Compose(string sentence, bool toTheFront)
    {
        ArgumentNullException.ThrowIfNull(sentence);

        var text = new StringBuilder(toTheFront ? ToTheFront : string.Empty).Append(Clear).Append("\r\n  ");
        var column = 0;

        foreach (var word in sentence.Split(' '))
        {
            if (column > 0 && column + 1 + word.Length > Width)
            {
                text.Append("\r\n  ");
                column = 0;
            }
            else if (column > 0)
            {
                text.Append(' ');
                column++;
            }

            text.Append(word);
            column += word.Length;
        }

        return text.Append("\r\n").ToString();
    }
}
