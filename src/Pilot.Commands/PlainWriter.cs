using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// Where everything goes that a command prints: what a terminal would act on in place of showing it is left out (<see cref="PlainText.Of"/>). A line holds what others wrote (another machine, an issue, a job's log), and no
/// command has to think of that. What pilot itself draws with such characters, links and rendered Markdown, goes to <paramref name="inner"/> past this.
/// </summary>
internal sealed class PlainWriter(TextWriter inner) : TextWriter
{
    public override System.Text.Encoding Encoding => inner.Encoding;

    public override IFormatProvider FormatProvider => inner.FormatProvider;

    // Half of a character that takes two is let through: the two are seen together where a text is written as one.
    public override void Write(char value) => inner.Write(PlainText.Shows(value) ? value : ' ');

    public override void Write(string? value) => inner.Write(value is null ? null : PlainText.Of(value));

    public override void Write(ReadOnlySpan<char> buffer) => inner.Write(PlainText.Of(buffer.ToString()));

    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    public override void WriteLine() => inner.WriteLine();

    public override void WriteLine(string? value) => inner.WriteLine(value is null ? null : PlainText.Of(value));

    public override Task WriteAsync(char value) => inner.WriteAsync(PlainText.Shows(value) ? value : ' ');

    public override Task WriteAsync(string? value) => inner.WriteAsync(value is null ? null : PlainText.Of(value));

    public override Task WriteAsync(char[] buffer, int index, int count) => WriteAsync(new string(buffer, index, count));

    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(PlainText.Of(buffer.ToString()).AsMemory(), cancellationToken);

    public override Task WriteLineAsync() => inner.WriteLineAsync();

    public override Task WriteLineAsync(string? value) => inner.WriteLineAsync(value is null ? null : PlainText.Of(value));

    public override void Flush() => inner.Flush();

    public override Task FlushAsync() => inner.FlushAsync();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
}
