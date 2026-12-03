using RDCore.External.Interaction;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Formatting;
using System.Globalization;
using System.Text;

namespace RDCore.CLI.App.Console;

/// <summary>
/// What can be written at the cursor of a line typed at a prompt: the items of a completion list.
/// </summary>
/// <param name="line">The line, as it is typed so far.</param>
/// <param name="cursor">Where the cursor is in it.</param>
/// <param name="token">Cancelled when the list is not needed any more: the word it was asked for is not being typed now.</param>
/// <returns>The items; none when nothing is to be offered there.</returns>
public delegate Task<IReadOnlyList<CompletionItem>> ConsoleCompletionSource(string line, int cursor, CancellationToken token);

/// <summary>
/// Where a prompt's line editor asks what the call being typed takes: the signature help of the line as it is typed so far, at the cursor; <see langword="null"/>
/// where no call is being typed.
/// </summary>
/// <param name="line">The line, as it is typed so far.</param>
/// <param name="cursor">Where the cursor is in it.</param>
/// <param name="token">A token that cancels the request: the line has moved on.</param>
public delegate Task<SignatureHelp?> ConsoleSignatureSource(string line, int cursor, CancellationToken token);

/// <summary>
/// The line of a shell's prompt as an editor has it: typed and edited in place, with the lines entered before it a key away, and a completion list that drops
/// down under the word that is typed - the member list after a <c>.</c>, the names that complete a word as it is typed, or on <kbd>Ctrl</kbd>+<kbd>Space</kbd>.
/// </summary>
/// <remarks>
/// <para>
/// The keys are an editor's. A character is typed at the cursor; <kbd>Backspace</kbd> and <kbd>Delete</kbd> erase around it; the arrow keys, <kbd>Home</kbd> and
/// <kbd>End</kbd> move it, and with <kbd>Ctrl</kbd> the left and right arrows move it a word at a time. <kbd>Up</kbd> and <kbd>Down</kbd> go through the lines
/// entered before; <kbd>Esc</kbd> clears the line; <kbd>Enter</kbd> enters it.
/// </para>
/// <para>
/// The list opens on its own after a <c>.</c>, and when a word starts to be typed, except the name after a <c>!</c>; <kbd>Ctrl</kbd>+<kbd>Space</kbd> or <kbd>Ctrl</kbd>+<kbd>J</kbd>
/// opens it where the cursor is (the VBE's <em>Complete Word</em> and <em>List Members</em>). Asking for it never holds up what is typed: the keys go on being read
/// while the list is on its way, and the list that comes is narrowed to the word as it is by then. While it is open, <kbd>Up</kbd>, <kbd>Down</kbd>,
/// <kbd>PgUp</kbd> and <kbd>PgDn</kbd> move its selection, <kbd>Tab</kbd> puts the selected name in place of the word, and so does <kbd>Enter</kbd> - which enters
/// the line instead when the word is the name already. <kbd>Esc</kbd> closes it, and so does typing anything a name does not have in it.
/// </para>
/// <para>
/// An item that is a snippet (<c>insertTextFormat</c> <c>Snippet</c>, <see cref="Snippet"/>) of one line is put in place with its tab stops: the cursor is at the
/// first, its text selected, and what is typed replaces it - in each of its places at once, drawn as it is typed. <kbd>Tab</kbd> goes to the next tab stop and
/// <kbd>Shift</kbd>+<kbd>Tab</kbd> back to the one before - unless a completion list is open, as one opens on a word typed in a tab stop: <kbd>Tab</kbd> then
/// puts the selected name in place, in the tab stop and its other places, and the next <kbd>Tab</kbd> goes on, as an editor has it. The snippet is done at its
/// last tab stop, at <kbd>Esc</kbd>, at <kbd>Enter</kbd>, or once the cursor leaves
/// the tab stop it is at. The places of the tab stop the cursor is at are underlined. A snippet of more lines than one is put in place as its name: the line is
/// one line.
/// </para>
/// <para>
/// The list is drawn with ANSI escape sequences, under the line, at the column of the word; an output that does not understand them gets no list, and a line
/// read as a whole (<see cref="IConsoleKeys.IsInteractive"/> is not) is read as it is.
/// </para>
/// </remarks>
/// <param name="keys">Where the keys are read.</param>
/// <param name="output">Where the line is drawn.</param>
/// <param name="width">The cells of a line of the console.</param>
/// <param name="complete">Where the completion lists come from; none are shown without it.</param>
/// <param name="border">What the list is drawn with.</param>
public sealed class ConsolePromptEditor(IConsoleKeys keys, TextWriter output, Func<int> width, ConsoleCompletionSource? complete = null, ConsoleBorder? border = null)
{
    private const string ClearToEnd = "\u001b[K";
    private const string ClearLine = "\u001b[2K";
    private const string ReverseVideo = "\u001b[7m";
    private const string NormalVideo = "\u001b[27m";
    private const string Faint = "\u001b[2m";
    private const string NormalIntensity = "\u001b[22m";
    private const string Underline = "\u001b[4m";
    private const string NoUnderline = "\u001b[24m";

    // the fewest cells a description is wrapped to beside the column of the list; a list nearer the right edge than that has its description at the left one.
    private const int MinimumDescriptionWidth = 32;

    private readonly List<string> _history = [];
    private readonly IConsoleKeys _keys = keys;
    private readonly TextWriter _output = output;
    private readonly Func<int> _width = width;
    private readonly ConsoleCompletionSource? _complete = complete;
    private readonly ConsoleBorder _border = border ?? ConsoleBorder.Single;

    /// <summary>How many items of a completion list are in view at a time.</summary>
    public int ListHeight { get; init; } = ConsoleCompletionList.DefaultHeight;

    /// <summary>
    /// How many lines the description of the selected item takes under the list, at the most: its signature and its documentation, wrapped to the console.
    /// </summary>
    public int DescriptionHeight { get; init; } = 6;

    /// <summary>Whether the list opens on its own as a word starts to be typed; it always does after a <c>.</c> or a <c>!</c>.</summary>
    public bool CompleteWords { get; init; } = true;

    /// <summary>
    /// Whether the list opens on its own as a space is typed, given the line up to the cursor, with the space: the options that can be written next, before the first
    /// letter of them is typed. <see langword="null"/> for a list that opens only as a word starts.
    /// </summary>
    /// <remarks>
    /// The list is for the empty word at the cursor, and narrows as the word is typed. Nothing is asked for when <see cref="CompleteWords"/> is off.
    /// </remarks>
    public Func<string, bool>? ListAfterSpace { get; init; }

    /// <summary>The lines entered so far, the last one last.</summary>
    public IReadOnlyList<string> History => _history;

    /// <summary>
    /// What is drawn under the line while it is edited, above a completion list: a line for each piece of work the shell shows the progress of, say. Given the
    /// cells of a line of the console, which each of them fits in.
    /// </summary>
    public Func<int, IReadOnlyList<string>>? Status { get; set; }

    /// <summary>
    /// What the line, as it is typed, can go on as - the rest of it, drawn after it in ghost text, faint, while the cursor is at its end: the line a shell has by
    /// the number that is typed, say. <see langword="null"/>, or an empty string, when there is nothing to offer: what is typed is not the start of anything.
    /// </summary>
    /// <remarks>
    /// <kbd>→</kbd> at the end of the line takes the next token of the ghost text, and <kbd>Tab</kbd> - while no completion list is open - or <kbd>End</kbd>
    /// takes all of it: what is taken is typed, and is the line's like anything else typed. Once what is typed is not the start of what it could go on as, there
    /// is no ghost text.
    /// </remarks>
    public Func<string, string?>? Ghost { get; init; }

    /// <summary>
    /// Whether the line, once <kbd>Tab</kbd> has taken all of its ghost text (<see cref="Ghost"/>), is entered with it: a line the ghost text makes whole, such as
    /// the closer of a block a shell offers. Given the line with the ghost text typed. Taken with <kbd>End</kbd> or <kbd>→</kbd>, the ghost text never enters
    /// the line.
    /// </summary>
    public Func<string, bool>? EntersWithGhost { get; init; }

    /// <summary>
    /// Rows drawn under the line, faint, while it is edited: the lines a shell expects to follow it, say. Given the line as it is typed; none when it returns
    /// none. They are read-only: no key takes them. They are drawn under what <see cref="Status"/> says, and above what the call being typed takes.
    /// </summary>
    public Func<string, IReadOnlyList<string>>? GhostRows { get; set; }

    /// <summary>
    /// Where what the call being typed takes comes from: its signature, drawn on one line under the line with the parameter the argument at the cursor is given to
    /// underlined, and what the procedure and that parameter do under it, faint - the VBE's <em>Parameter Info</em>. None is shown without it.
    /// </summary>
    /// <remarks>
    /// It is asked for as an argument list opens and as an argument starts - after a <c>(</c>, a <c>,</c>, and a space, which starts the arguments of a call
    /// statement - and after a <c>)</c>, for the call around the one it closes; while one is shown, again whenever the line or the cursor moves. Asking never holds
    /// up what is typed. <kbd>Esc</kbd> closes it, and so does entering the line.
    /// </remarks>
    public ConsoleSignatureSource? Signature { get; init; }

    /// <summary>
    /// Whether something waits to be asked at the console while a line is read, which the keys of the line must not answer: a question the language server asks
    /// the shell's user. Gives a task that is done once something waits, and done at once while something does. None is asked without it and
    /// <see cref="AskInterjections"/>.
    /// </summary>
    /// <remarks>
    /// While nothing is typed on the line, and no list is open, what waits is asked at once: the line stops reading its key, the line and what is under it are
    /// erased, the question is asked with the keys typed from then on, and the line is drawn again. A key that came before the line stopped reading is the line's,
    /// as it would have been without the question: once it types something, the question waits for the line to be entered, and is asked by whatever reads the
    /// next one.
    /// </remarks>
    public Func<Task>? InterjectionWaiting { get; init; }

    /// <summary>
    /// Asks what waits to be asked (<see cref="InterjectionWaiting"/>), in the order it came, with the keys given: the prompt's, which it stopped reading to
    /// have it asked.
    /// </summary>
    public Action<IConsoleKeys>? AskInterjections { get; init; }

    /// <summary>
    /// What the drawing of the console is serialized on: the editor draws the line holding it, and whatever else draws at the console while a line is not being
    /// edited holds it too.
    /// </summary>
    public object Sync { get; } = new();

    /// <summary>Whether a line is being edited now: what is drawn of the shell's own is drawn under it then (<see cref="Status"/>), and not where the line is.</summary>
    public bool IsEditing => Volatile.Read(ref _editing) != 0;

    private int _editing;
    private TaskCompletionSource _invalidation = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Has the line drawn again, from any thread: what <see cref="Status"/> says has changed. Nothing is drawn while no line is being edited.
    /// </summary>
    public void Invalidate() => Interlocked.Exchange(ref _invalidation, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private Task Invalidation => Volatile.Read(ref _invalidation).Task;

    // set when what was drawn of the line was erased to write something above it: the line draws everything again, from the line down.
    private int _erased;

    /// <summary>
    /// Writes what is not the line's - a message the shell logs while the workspace loads, say - above the line while it is edited, and draws the line again under
    /// it; as it comes, while no line is.
    /// </summary>
    /// <remarks>
    /// Written over the line instead, a message would leave the line, and what is drawn under it, where the editor no longer knows them to be: a progress bar
    /// under the line stays on the console when its work is done, and the message lands in the middle of what is typed.
    /// </remarks>
    /// <param name="write">Writes it, at the start of a line: what it writes ends with a line break.</param>
    public void WriteAbove(Action write)
    {
        lock (Sync)
        {
            if (!IsEditing)
            {
                write();
                return;
            }

            // the line and everything under it are erased; what is written goes where the line was, and the line is drawn again after it.
            _output.Write("\r\u001b[J");
            _output.Flush();
            write();
            Volatile.Write(ref _erased, 1);
            Invalidate();
        }
    }

    /// <summary>
    /// Reads a line.
    /// </summary>
    /// <param name="token">Stops waiting for a key.</param>
    /// <param name="start">
    /// What the line starts as: a snippet of one line, put in place with the cursor at its first tab stop, such as a number a shell suggests, selected so
    /// that typing replaces it. A snippet of more lines, or none, starts an empty line; so does an input that is read as a whole line.
    /// </param>
    /// <returns>The line entered, or <see langword="null"/> at the end of the input.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled before the line was entered.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken token, Snippet? start = null)
    {
        if (!_keys.IsInteractive)
        {
            return _keys.ReadLine(token);
        }

        var line = new Line(this);
        Volatile.Write(ref _editing, 1);
        string entered;
        try
        {
            entered = await line.EditAsync(token, start is { IsMultiline: false } ? start : null);
        }
        finally
        {
            Volatile.Write(ref _editing, 0);
        }

        if (entered.Length > 0 && (_history.Count == 0 || _history[^1] != entered))
        {
            _history.Add(entered);
        }

        return entered;
    }

    private static bool IsNameCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';

    private static string ToColumn(int column) => $"\u001b[{column}G";

    /// <summary>
    /// How many characters the keys that move the cursor back have read, to find where the character before it starts: what such a key costs, which is a few
    /// characters, and never the line from its start.
    /// </summary>
    internal long CharactersReadBack { get; private set; }

    // one line, as it is edited: its text and its cursor, the list that is open on it, and what of both is drawn.
    private sealed class Line(ConsolePromptEditor editor)
    {
        private readonly StringBuilder _text = new();
        private int _cursor;
        private int _history;
        private string _draft = string.Empty;
        private int _start;

        private ConsoleCompletionList? _list;
        private int _anchor;
        private Task<IReadOnlyList<CompletionItem>>? _asked;
        private int _askedAnchor;
        private bool _askedOfFirstCharacter;
        private bool _listOfFirstCharacter;
        private CancellationTokenSource? _asking;
        private SignatureHelp? _signature;
        private Task<SignatureHelp?>? _signing;
        private CancellationTokenSource? _signingCancellation;
        private readonly List<string> _drawn = [];
        private bool _forgotten;
        private int _reservedRows;

        // the snippet whose tab stops are being filled in, while they are.
        private ConsoleSnippetSession? _snippet;

        // the first half of a character of two UTF-16 units, typed, until the second is.
        private char? _highSurrogate;

        private TextWriter Output => editor._output;

        // the line as text, made again only once it is edited: a key that only moves the cursor does not copy a long line.
        private string Text => _textAsItIs ??= _text.ToString();

        private string? _textAsItIs;

        public async Task<string> EditAsync(CancellationToken token, Snippet? start)
        {
            _history = editor._history.Count;
            if (start is not null)
            {
                _text.Append(start.Text);
                var session = ConsoleSnippetSession.Start(start, 0);
                _cursor = session.Next() ?? start.Text.Length;
                _snippet = session.IsDone ? null : session;
            }

            Task<ConsoleKeyInfo>? key = null;
            var invalidated = editor.Invalidation;

            // a key is read with a token of the line's own, which a question asked at the line stops the read with (Interject).
            var reading = CancellationTokenSource.CreateLinkedTokenSource(token);

            // a line erased to write above it after the last one was entered was not this one: this one has nothing drawn yet.
            Volatile.Write(ref editor._erased, 0);
            Draw();
            try
            {
                while (true)
                {
                    var readingToken = reading.Token;
                    var read = key ??= Task.Run(() => editor._keys.ReadKey(readingToken), CancellationToken.None);

                    // a list or a signature that is there is shown before the next key is taken - Task.WhenAny answers the first of those that are done, in
                    // the order they are given - and what is drawn under the line is drawn again when it changes.
                    List<Task> waiting = [];
                    if (_asked is { } asked)
                    {
                        waiting.Add(asked);
                    }

                    if (_signing is { } signing)
                    {
                        waiting.Add(signing);
                    }

                    // a question that waits is asked at a line where nothing is typed - after a key that is pressed already, which may type something - and
                    // on any other line, waits for it to be entered.
                    waiting.AddRange([read, invalidated]);
                    var interjection = IsIdle && editor.AskInterjections is not null ? editor.InterjectionWaiting?.Invoke() : null;
                    if (interjection is not null)
                    {
                        waiting.Add(interjection);
                    }

                    var done = await Task.WhenAny(waiting);
                    if (done == interjection)
                    {
                        (key, reading) = await InterjectAsync(read, reading, token);
                        Draw();
                        continue;
                    }

                    if (done == _asked)
                    {
                        Arrived(await _asked!);
                        Draw();
                        continue;
                    }

                    if (done == _signing)
                    {
                        Signed(await _signing!);
                        Draw();
                        continue;
                    }

                    if (done == invalidated)
                    {
                        invalidated = editor.Invalidation;
                        Forget();
                        Draw();
                        continue;
                    }

                    var pressed = await read;
                    key = null;
                    if (Press(pressed))
                    {
                        // the line is entered: nothing is left under it, for what is written after it is written there.
                        Close();
                        CloseSignature();
                        (_cursor, _start) = (_text.Length, 0);
                        Draw(entered: true);
                        // the console is written synchronously, as everything that draws the line writes it (Draw, WriteAbove).
#pragma warning disable VSTHRD103
                        Output.WriteLine();
#pragma warning restore VSTHRD103
                        return Text;
                    }

                    Draw();
                }
            }
            finally
            {
                if (_asking is { } asking)
                {
                    await asking.CancelAsync();
                }

                if (_signingCancellation is { } signing)
                {
                    await signing.CancelAsync();
                }

                // a key the line was still waiting for is not read for a line that is no more; its token is let go of once the read stops.
                await reading.CancelAsync();
                if (key is { IsCompleted: false } pending)
                {
                    var stopped = reading;
                    _ = pending.ContinueWith(_ => stopped.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                else
                {
                    reading.Dispose();
                }
            }
        }

        // nothing is typed on the line, and nothing is open under it.
        private bool IsIdle => _text.Length == 0 && _list is null && _snippet is null;

        // what waits is asked where the line was, once the line stops reading its key: a key that came before it stopped is the line's, which presses it before
        // anything is asked - a question asked at a line where nothing is typed, so that it waits once the key types something. Otherwise the question reads the
        // keys typed from now on, and the line is drawn again after it, from the line down. The key the line has, if it came, and the token it reads the next with.
        private async Task<(Task<ConsoleKeyInfo>? Key, CancellationTokenSource Reading)> InterjectAsync(
            Task<ConsoleKeyInfo> key, CancellationTokenSource reading, CancellationToken token)
        {
            await reading.CancelAsync();
            try
            {
                await key;
                return (key, Renewed());
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }

            var renewed = Renewed();
            // the console is drawn synchronously, holding Sync, as everything that draws it does.
#pragma warning disable VSTHRD103
            lock (editor.Sync)
            {
                Output.Write("\r\u001b[J");
                Output.Flush();
                Volatile.Write(ref editor._erased, 1);
            }
#pragma warning restore VSTHRD103

            editor.AskInterjections!(editor._keys);
            return (null, renewed);

            // the read stopped: what the line reads from now on is read with a token of its own again.
            CancellationTokenSource Renewed()
            {
                reading.Dispose();
                return CancellationTokenSource.CreateLinkedTokenSource(token);
            }
        }

        // what a key does; whether the line is entered.
        private bool Press(ConsoleKeyInfo key)
        {
            var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
            if (_list is { IsEmpty: false } list)
            {
                switch (key.Key)
                {
                    case ConsoleKey.UpArrow:
                        list.Move(-1);
                        return false;
                    case ConsoleKey.DownArrow:
                        list.Move(+1);
                        return false;
                    case ConsoleKey.PageUp:
                        list.Move(-list.Height);
                        return false;
                    case ConsoleKey.PageDown:
                        list.Move(+list.Height);
                        return false;
                    case ConsoleKey.Tab:
                        Commit();
                        return false;
                    case ConsoleKey.Enter when list.SelectedItem is { } item && !string.Equals(TextOf(item), Word(), StringComparison.Ordinal):
                        Commit();
                        return false;
                    case ConsoleKey.Escape:
                        Close();
                        return false;
                }
            }

            // a snippet's tab stops: Tab goes to the next one, Shift+Tab to the one before; Escape leaves them as they are, and Enter enters the line.
            if (_snippet is { } snippet && !control)
            {
                switch (key.Key)
                {
                    case ConsoleKey.Tab:
                        var moved = key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? snippet.Previous() : snippet.Next();
                        _cursor = moved ?? _cursor;
                        if (snippet.IsDone)
                        {
                            _snippet = null;
                        }

                        Follow();
                        return false;
                    case ConsoleKey.Escape:
                        _snippet = null;
                        return false;
                    case ConsoleKey.Enter:
                        _snippet = null;
                        break;
                }
            }

            // the ghost text is taken a token at a time, or all of it - and typed, as if it had been.
            if (GhostText() is { Length: > 0 } ghost && !control)
            {
                switch (key.Key)
                {
                    case ConsoleKey.RightArrow:
                        Take(ghost[..NextTokenOf(ghost)]);
                        return false;
                    case ConsoleKey.Tab:
                        Take(ghost);
                        return editor.EntersWithGhost?.Invoke(Text) == true;
                    case ConsoleKey.End:
                        Take(ghost);
                        return false;
                }
            }

            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    return true;
                case ConsoleKey.Escape when _signature is not null:
                    CloseSignature();
                    return false;
                case ConsoleKey.Escape:
                    _text.Clear();
                    _textAsItIs = null;
                    _cursor = 0;
                    Close();
                    CloseSignature();
                    return false;
                case ConsoleKey.UpArrow:
                    _snippet = null;
                    Recall(-1);
                    CloseSignature();
                    return false;
                case ConsoleKey.DownArrow:
                    _snippet = null;
                    Recall(+1);
                    CloseSignature();
                    return false;
                case ConsoleKey.Spacebar or ConsoleKey.J when control:
                    Ask(WordStart());
                    return false;
                case ConsoleKey.Backspace:
                    if (_snippet is { IsSelected: true } erased)
                    {
                        Edit(erased.Current.Start, erased.Current.Length, string.Empty);
                    }
                    else if (_cursor > 0)
                    {
                        // a character as it is seen: a surrogate pair, an emoji and its selector, a letter and its accent.
                        var before = PreviousElementLength();
                        Edit(_cursor - before, before, string.Empty);
                    }

                    Follow();
                    FollowSignature();
                    return false;
                case ConsoleKey.Delete:
                    if (_snippet is { IsSelected: true } deleted)
                    {
                        Edit(deleted.Current.Start, deleted.Current.Length, string.Empty);
                    }
                    else if (_cursor < _text.Length)
                    {
                        Edit(_cursor, StringInfo.GetNextTextElementLength(Text, _cursor), string.Empty);
                    }

                    Follow();
                    FollowSignature();
                    return false;
                case ConsoleKey.LeftArrow:
                    _cursor = control ? PreviousWord() : _cursor - PreviousElementLength();
                    Moved();
                    Follow();
                    FollowSignature();
                    return false;
                case ConsoleKey.RightArrow:
                    _cursor = control ? NextWord() : _cursor < _text.Length ? _cursor + StringInfo.GetNextTextElementLength(Text, _cursor) : _cursor;
                    Moved();
                    Follow();
                    FollowSignature();
                    return false;
                case ConsoleKey.Home:
                    _cursor = 0;
                    Moved();
                    Follow();
                    FollowSignature();
                    return false;
                case ConsoleKey.End:
                    _cursor = _text.Length;
                    Moved();
                    Follow();
                    FollowSignature();
                    return false;
            }

            if (key.KeyChar is var typed and not '\0' && !char.IsControl(typed))
            {
                // a character of two UTF-16 units comes as two keys: the first is held until the second, and the line never has half of it.
                if (char.IsHighSurrogate(typed))
                {
                    _highSurrogate = typed;
                    return false;
                }

                // the second half of such a character with no first half before it is half of nothing, and is not typed.
                if (char.IsLowSurrogate(typed) && _highSurrogate is null)
                {
                    return false;
                }

                var character = _highSurrogate is { } high && char.IsLowSurrogate(typed) ? $"{high}{typed}" : typed.ToString();
                _highSurrogate = null;

                // what is typed over a snippet's selected tab stop replaces it.
                if (_snippet is { IsSelected: true } replaced)
                {
                    Edit(replaced.Current.Start, replaced.Current.Length, character);
                }
                else
                {
                    Edit(_cursor, 0, character);
                }

                // a word starts with a letter, or with a digit - the line number an argument can be - and the list is asked for once, as it starts.
                // The name after a bang is a dictionary access's, which nothing declares: no list is asked for it.
                var startsWord = char.IsLetterOrDigit(typed)
                    && (_cursor == character.Length || _text[_cursor - character.Length - 1] is var before && !IsNameCharacter(before) && before != '!');

                // an argument list opens, an argument starts, or one closes: what the call takes is asked for again.
                if (typed is '(' or ',' or ' ' or ')')
                {
                    AskSignature();
                }

                // the members after a dot; the name after a bang is a dictionary access's, which nothing declares.
                if (typed == '.')
                {
                    Ask(_cursor);
                }
                else if (typed == ' ' && editor.CompleteWords && editor.ListAfterSpace?.Invoke(Text[.._cursor]) == true)
                {
                    // the options that can be written next are there before the first letter of them is: the word at the cursor is empty.
                    Ask(_cursor);
                }
                else if (startsWord && editor.CompleteWords && _list is null && _asked is null)
                {
                    Ask(_cursor - 1);
                }
                else
                {
                    Follow();
                }
            }

            return false;
        }

        // what the line can go on as, after the cursor at its end; nothing while the cursor is anywhere else in it.
        private string GhostText()
            => _cursor == _text.Length && editor.Ghost?.Invoke(Text) is { Length: > 0 } ghost ? ghost : string.Empty;

        // the length of the next token of the ghost text, with the blanks before it: a name, a string literal, or any other character.
        private static int NextTokenOf(string ghost)
        {
            var index = 0;
            while (index < ghost.Length && char.IsWhiteSpace(ghost[index]))
            {
                index++;
            }

            if (index >= ghost.Length)
            {
                return ghost.Length;
            }

            if (IsNameCharacter(ghost[index]))
            {
                while (index < ghost.Length && IsNameCharacter(ghost[index]))
                {
                    index++;
                }

                return index;
            }

            if (ghost[index] == '"')
            {
                var closing = ghost.IndexOf('"', index + 1);
                return closing < 0 ? ghost.Length : closing + 1;
            }

            return index + 1;
        }

        // text taken from the ghost text is typed at the end of the line.
        private void Take(string taken)
        {
            _snippet = null;
            _text.Append(taken);
            _textAsItIs = null;
            _cursor = _text.Length;
            Follow();
        }

        // the start of the word the cursor is in, or at the end of.
        private int WordStart()
        {
            var start = _cursor;
            while (start > 0 && IsNameCharacter(_text[start - 1]))
            {
                start--;
            }

            return start;
        }

        // what is typed of the word the list is for.
        private string Word() => _text.ToString(_anchor, Math.Max(0, _cursor - _anchor));

        private int PreviousWord()
        {
            var index = _cursor;
            while (index > 0 && !IsNameCharacter(_text[index - 1]))
            {
                index--;
            }

            while (index > 0 && IsNameCharacter(_text[index - 1]))
            {
                index--;
            }

            return index;
        }

        private int NextWord()
        {
            var index = _cursor;
            while (index < _text.Length && IsNameCharacter(_text[index]))
            {
                index++;
            }

            while (index < _text.Length && !IsNameCharacter(_text[index]))
            {
                index++;
            }

            return index;
        }

        private void Recall(int by)
        {
            var history = editor._history;
            if (history.Count == 0)
            {
                return;
            }

            if (_history == history.Count)
            {
                _draft = Text;
            }

            _history = Math.Clamp(_history + by, 0, history.Count);
            _text.Clear().Append(_history == history.Count ? _draft : history[_history]);
            _textAsItIs = null;
            _cursor = _text.Length;
            Close();
        }

        private void Ask(int anchor)
        {
            if (editor._complete is not { } complete)
            {
                return;
            }

            Close();
            _asking = new CancellationTokenSource();
            _askedAnchor = anchor;

            // the list of the word's first character, wherever the cursor is in the word: it holds what every longer word matches, and what the word matches
            // once it is shorter again, down to that character.
            _askedOfFirstCharacter = _cursor > anchor;
            _asked = AskAsync(complete, Text, Math.Min(_cursor, anchor + 1), _asking.Token);
        }

        private static async Task<IReadOnlyList<CompletionItem>> AskAsync(ConsoleCompletionSource complete, string text, int cursor, CancellationToken token)
        {
            try
            {
                return await complete(text, cursor, token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // a list that cannot be had is no list: typing goes on.
                return [];
            }
        }

        private void Arrived(IReadOnlyList<CompletionItem> items)
        {
            _asked = null;
            if (!IsWordAt(_askedAnchor) || items.Count == 0)
            {
                return;
            }

            _anchor = _askedAnchor;
            _listOfFirstCharacter = _askedOfFirstCharacter;
            _list = new ConsoleCompletionList(items, editor.ListHeight);
            _list.Filter(Word());
        }

        // the list goes with the word it is for while the cursor is in it, and nothing but a name is typed between its start and the cursor.
        private bool IsWordAt(int anchor)
        {
            if (_cursor < anchor || anchor > _text.Length)
            {
                return false;
            }

            for (var index = anchor; index < _cursor; index++)
            {
                if (!IsNameCharacter(_text[index]))
                {
                    return false;
                }
            }

            return true;
        }

        // the list follows what is typed: narrowed to the word, or closed once the cursor leaves it - and a list on its way is not wanted any more either.
        private void Follow()
        {
            if (_asked is not null && !IsWordAt(_askedAnchor))
            {
                Close();
            }

            // a list of the word's first character on its way is no list of the empty word either: the cursor back at the word's start, it is asked for.
            if (_asked is not null && _askedOfFirstCharacter && _cursor == _askedAnchor)
            {
                Ask(_askedAnchor);
                return;
            }

            if (_list is null)
            {
                return;
            }

            if (!IsWordAt(_anchor))
            {
                Close();
                return;
            }

            // the list of the word's first character holds nothing the empty word alone matches: the list of the empty word is asked for.
            if (_cursor == _anchor && _listOfFirstCharacter)
            {
                Ask(_anchor);
                return;
            }

            _list.Filter(Word());
        }

        private void Commit()
        {
            if (_list?.SelectedItem is not { } item)
            {
                return;
            }

            // the whole word is replaced, what is after the cursor of it too.
            var end = _cursor;
            while (end < _text.Length && IsNameCharacter(_text[end]))
            {
                end++;
            }

            // a snippet of one line is put in place with its tab stops, the cursor at the first of them.
            if (SnippetOf(item) is { } snippet)
            {
                _snippet = null;
                _text.Remove(_anchor, end - _anchor).Insert(_anchor, snippet.Text);
                _textAsItIs = null;
                var session = ConsoleSnippetSession.Start(snippet, _anchor);
                _cursor = session.Next() ?? _anchor + snippet.Text.Length;
                _snippet = session.IsDone ? null : session;
                Close();
                return;
            }

            Edit(_anchor, end - _anchor, TextOf(item));
            Close();
        }

        // the snippet an item puts in place, when it is one of a line; a snippet of more lines is put in place as its name.
        private static Snippet? SnippetOf(CompletionItem item)
            => item.InsertTextFormat == InsertTextFormat.Snippet && Snippet.TryParse(item.InsertText ?? item.Label, out var snippet) && !snippet.IsMultiline ? snippet : null;

        // the text an item puts in place of the word.
        private static string TextOf(CompletionItem item)
            => item.InsertTextFormat != InsertTextFormat.Snippet ? item.InsertText ?? item.Label
                : SnippetOf(item) is { } snippet ? snippet.Text
                : item.Label;

        // an edit of the line: in the tab stop of a snippet the cursor is at, in each of its places; anywhere else, where it is, and the snippet is done.
        private void Edit(int position, int removed, string inserted)
        {
            _textAsItIs = null;
            if (_snippet is { } snippet && snippet.TryEdit(_text, ref _cursor, position, removed, inserted))
            {
                return;
            }

            _snippet = null;
            _text.Remove(position, removed).Insert(position, inserted);
            _cursor = position + inserted.Length;
        }

        // the cursor moved: the snippet's tab stop is not selected any more, and the snippet is done once the cursor is out of it.
        private void Moved()
        {
            if (_snippet is not { } snippet)
            {
                return;
            }

            snippet.Deselect();
            if (!snippet.IsInCurrent(_cursor))
            {
                _snippet = null;
            }
        }

        // as much of the text as the cells hold, a character as it is seen at a time - none cut in half, each as wide as the console draws it.
        private static string Fitted(string text, int cells)
        {
            var length = 0;
            var width = 0;
            var elements = StringInfo.GetTextElementEnumerator(text);
            while (elements.MoveNext())
            {
                var element = elements.GetTextElement();
                var next = ConsoleText.WidthOf(element);
                if (width + next > cells)
                {
                    break;
                }

                width += next;
                length += element.Length;
            }

            return text[..length];
        }

        // where the character as it is seen that a position is in starts: read from an ASCII character before it, which starts one, or from the line's start.
        private static int ElementStartAtOrBefore(string text, int position)
        {
            var from = position;
            while (from > 0 && position - from < 256 && !(text[from] < 0x80 && !(text[from] == '\n' && text[from - 1] == '\r')))
            {
                from--;
            }

            if (position - from >= 256)
            {
                from = 0;
            }

            var start = from;
            for (var at = from; at <= position && at < text.Length; at += Math.Max(1, StringInfo.GetNextTextElementLength(text, at)))
            {
                start = at;
            }

            return start;
        }

        // how long the character as it is seen before the cursor is: one, two for a surrogate pair, more for an emoji and its selector.
        private int PreviousElementLength()
        {
            // read from the last place before the cursor that a character as it is seen starts at: an ASCII character starts one (but the line feed of a CR LF),
            // so the line is not read from its start at each key; from its start when none is near.
            var text = Text;
            var from = _cursor - 1;
            while (from > 0 && _cursor - from < 256 && !(text[from] < 0x80 && !(text[from] == '\n' && text[from - 1] == '\r')))
            {
                from--;
            }

            if (_cursor - from >= 256)
            {
                from = 0;
            }

            var at = Math.Max(0, from);
            var last = at;
            while (at < _cursor)
            {
                last = at;
                at += Math.Max(1, StringInfo.GetNextTextElementLength(text, at));
            }

            editor.CharactersReadBack += _cursor - Math.Max(0, from);
            return _cursor - last;
        }

        // the line as it is shown, the places of the tab stop of a snippet the cursor is at underlined.
        private string Marked(string shown)
        {
            if (_snippet is not { } snippet)
            {
                return shown;
            }

            var marked = new StringBuilder();
            var at = 0;
            foreach (var (start, length) in snippet.CurrentPlaces)
            {
                var from = Math.Clamp(start - _start, 0, shown.Length);
                var to = Math.Clamp(start + length - _start, 0, shown.Length);
                if (to <= from || from < at)
                {
                    continue;
                }

                marked.Append(shown, at, from - at).Append(Underline).Append(shown, from, to - from).Append(NoUnderline);
                at = to;
            }

            return marked.Append(shown, at, shown.Length - at).ToString();
        }

        private void Close()
        {
            _asking?.Cancel();
            _asking = null;
            _asked = null;
            _list = null;
        }

        // what the call at the cursor takes is asked for; a signature on its way is not wanted any more, and the one shown stays until the new one comes.
        private void AskSignature()
        {
            if (editor.Signature is not { } source)
            {
                return;
            }

            _signingCancellation?.Cancel();
            _signingCancellation = new CancellationTokenSource();
            _signing = AskSignatureAsync(source, Text, _cursor, _signingCancellation.Token);
        }

        private static async Task<SignatureHelp?> AskSignatureAsync(ConsoleSignatureSource source, string text, int cursor, CancellationToken token)
        {
            try
            {
                return await source(text, cursor, token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // a signature that cannot be had is none: typing goes on.
                return null;
            }
        }

        private void Signed(SignatureHelp? help)
        {
            _signing = null;
            _signature = help is { Signatures: { } signatures } && signatures.Any() ? help : null;
        }

        // a signature that is shown follows the cursor: the argument it is in, or the call it is in, may be another one now.
        private void FollowSignature()
        {
            if (_signature is not null || _signing is not null)
            {
                AskSignature();
            }
        }

        private void CloseSignature()
        {
            _signingCancellation?.Cancel();
            _signingCancellation = null;
            _signing = null;
            _signature = null;
        }

        // ---- drawing ----

        // the line, and what is under it - unless the line is entered, which leaves nothing under it.
        private void Draw(bool entered = false)
        {
            lock (editor.Sync)
            {
                // taken here rather than when the line is told it was invalidated: a key that is waiting is drawn first, and it draws on erased rows too.
                if (Interlocked.Exchange(ref editor._erased, 0) == 1)
                {
                    Forget(erased: true);
                }

                var columns = Math.Max(10, editor._width());

                // the line scrolls to keep the cursor in it, when it is longer than the console is wide.
                var room = columns - 1;
                // in cells, not characters: a wide character (名) takes two of them, and the cursor is drawn after the cells of what is before it.
                var text = Text;
                _start = Math.Clamp(_start, 0, _cursor);

                // a cursor far from where the line was drawn from - End on a long line - is caught up with from a character near it, not one at a time.
                if (_cursor - _start > room * 4)
                {
                    _start = ElementStartAtOrBefore(text, _cursor - room * 4);
                }

                while (_start < _cursor && ConsoleText.WidthOf(text[_start.._cursor]) > room - 1)
                {
                    _start += Math.Max(1, StringInfo.GetNextTextElementLength(text, _start));
                }

                var shown = Fitted(text.Substring(_start, Math.Min(text.Length - _start, room * 4 + 8)), room);

                Output.Write('\r');
                Output.Write(entered ? shown : Marked(shown));

                // what the line can go on as, faint after it, in what is left of the line; a line that is entered has none.
                if (!entered && GhostText() is { Length: > 0 } ghost && room - ConsoleText.WidthOf(shown) > 0)
                {
                    Output.Write(Faint);
                    Output.Write(ConsoleText.Truncate(ghost, room - ConsoleText.WidthOf(shown)));
                    Output.Write(NormalIntensity);
                }

                Output.Write(ClearToEnd);
                DrawUnder(columns, entered);
                Output.Write(ToColumn(ConsoleText.WidthOf(text[_start.._cursor]) + 1));
                Output.Flush();
            }
        }

        // under the line: what the editor is given to show there (Status), and the list under it, at the column of its word - its border, the items in view, the
        // selected one in reverse video, and what the selected one is.
        private void DrawUnder(int columns, bool entered)
        {
            var rows = new List<string>();
            if (!entered && editor.Status?.Invoke(columns) is { } status)
            {
                rows.AddRange(status.Select(row => ToColumn(1) + row));
            }

            if (!entered && editor.GhostRows?.Invoke(Text) is { Count: > 0 } ghostRows)
            {
                rows.AddRange(ghostRows.Select(row => $"{ToColumn(1)}{Faint}{ConsoleText.Truncate(row, columns - 1)}{NormalIntensity}"));
            }

            if (!entered)
            {
                rows.AddRange(SignatureRows(columns));
            }

            if (_list is { IsEmpty: false } list)
            {
                // a list can have a thousand items, and is drawn at each key: only the ones in view are written, and its width is the list's to know.
                var border = editor._border;
                var inner = Math.Clamp(list.LongestLabel + 4, 16, Math.Max(16, Math.Min(48, columns - 2)));
                var column = Math.Clamp(_anchor < _start ? 0 : ConsoleText.WidthOf(Text[_start..Math.Min(_anchor, _text.Length)]), 0, Math.Max(0, columns - inner - 2));
                var margin = ToColumn(column + 1);

                var more = list.Top > 0 ? " ▲ " : string.Empty;
                rows.Add($"{margin}{border.TopLeft}{new string(border.Horizontal, inner - more.Length)}{more}{border.TopRight}");
                for (var index = list.Top; index < Math.Min(list.Items.Count, list.Top + list.Height); index++)
                {
                    var label = $"{GlyphOf(list.Items[index].Kind)} {list.Items[index].Label}";
                    var cell = ConsoleText.PadToWidth(" " + ConsoleText.Truncate(label, inner - 1), inner);
                    rows.Add(index == list.Selected
                        ? $"{margin}{border.Vertical}{ReverseVideo}{cell}{NormalVideo}{border.Vertical}"
                        : $"{margin}{border.Vertical}{cell}{border.Vertical}");
                }

                var position = $" {list.Selected + 1}/{list.Items.Count} ";
                var below = list.Top + list.Height < list.Items.Count ? "▼" : border.Horizontal.ToString();
                var fill = Math.Max(0, inner - position.Length - 1);
                rows.Add($"{margin}{border.BottomLeft}{new string(border.Horizontal, fill)}{position}{below}{border.BottomRight}");

                rows.AddRange(DescriptionOf(list.SelectedItem, column, columns));
            }

            // the rows a list needs are made once, under the line - the console scrolls up when the line is at its bottom - and the cursor goes back up to it.
            if (rows.Count > _reservedRows)
            {
                Output.Write(new string('\n', rows.Count));
                Output.Write($"\u001b[{rows.Count}A");
                _reservedRows = rows.Count;
                _drawn.Clear();
            }

            // a row that is what it was is not written again: a key moves the selection of a list, and two of its rows change; the console is slow to write to.
            var drawn = Math.Max(rows.Count, _drawn.Count);
            var down = 0;
            for (var index = 0; index < drawn; index++)
            {
                down++;
                var row = index < rows.Count ? rows[index] : null;
                if (!_forgotten && index < _drawn.Count && _drawn[index] == row)
                {
                    continue;
                }

                Output.Write($"\u001b[{down}B\r");
                Output.Write(ClearLine);
                Output.Write(row ?? string.Empty);
                down = 0;
            }

            var moved = drawn - down;
            if (moved > 0)
            {
                Output.Write($"\u001b[{moved}A");
            }

            _forgotten = false;
            _drawn.Clear();
            _drawn.AddRange(rows);
        }

        // what is under the line was drawn over by someone else (the output of a program, a progress line): every row of it is written again, and the rows it
        // no longer has are cleared, as when a bar's work ends. When it was erased to write above the line (WriteAbove), the rows under the line are gone too,
        // and are made again.
        private void Forget(bool erased = false)
        {
            if (erased)
            {
                _drawn.Clear();
                _reservedRows = 0;
            }
            else
            {
                _forgotten = true;
            }
        }

        // what the selected item is, under the list: its signature, then what its documentation says of it, faint - each wrapped to the console, and no more lines
        // of them than the editor gives a description. A list that drops down near the right edge has its description start at the left one, where it has room.
        private IEnumerable<string> DescriptionOf(CompletionItem? item, int column, int columns)
        {
            if (item is null)
            {
                return [];
            }

            var start = columns - column - 1 >= MinimumDescriptionWidth ? column : 0;
            var width = Math.Max(1, columns - start - 1);
            var margin = ToColumn(start + 1);

            var documentation = item.Documentation is { } content ? content.HasMarkupContent ? content.MarkupContent?.Value : content.String : null;
            IEnumerable<string> lines =
            [
                .. item.Detail is { Length: > 0 } detail ? ConsoleText.Wrap(detail, width).Select(line => margin + line) : [],
                .. documentation is { Length: > 0 } text ? ConsoleText.Wrap(text, width).Select(line => $"{margin}{Faint}{line}{NormalIntensity}") : [],
            ];

            return lines.Take(editor.DescriptionHeight);
        }

        // what the call being typed takes: its signature on one line, the parameter of the argument at the cursor underlined - a signature longer than the line is
        // shown from a little before that parameter - then what the procedure does and what that parameter is, faint, each wrapped to the console.
        private IEnumerable<string> SignatureRows(int columns)
        {
            if (_signature is not { } help || help.Signatures.FirstOrDefault() is not { } signature)
            {
                return [];
            }

            var width = Math.Max(1, columns - 1);
            var margin = ToColumn(1);
            var active = help.ActiveParameter ?? signature.ActiveParameter;
            var parameter = active is int index ? signature.Parameters?.ElementAtOrDefault(index) : null;
            (int Start, int End)? range = parameter is { Label.IsRange: true } ? parameter.Label.Range : null;

            var label = signature.Label;
            var from = range is { } shown && shown.End > width - 1 ? Math.Clamp(shown.Start - 4, 0, label.Length) : 0;
            var visible = ConsoleText.Truncate(label[from..], width);
            var line = range is { } underlined && underlined.Start >= from && underlined.Start - from < visible.Length
                ? string.Concat(
                    visible[..(underlined.Start - from)],
                    Underline,
                    visible[(underlined.Start - from)..Math.Min(visible.Length, underlined.End - from)],
                    NoUnderline,
                    visible[Math.Min(visible.Length, underlined.End - from)..])
                : visible;

            var said = signature.Documentation is { } documentation ? documentation.HasMarkupContent ? documentation.MarkupContent?.Value : documentation.String : null;
            var parameterSaid = parameter?.Documentation is { } parameterDocumentation
                ? parameterDocumentation.HasMarkupContent ? parameterDocumentation.MarkupContent?.Value : parameterDocumentation.String
                : null;
            var parameterName = range is { } named ? ParameterNameOf(label[named.Start..named.End]) : null;

            IEnumerable<string> notes =
            [
                .. said is { Length: > 0 } text ? ConsoleText.Wrap(text, width) : [],
                .. parameterSaid is { Length: > 0 } note ? ConsoleText.Wrap(parameterName is null ? note : $"{parameterName}: {note}", width) : [],
            ];

            return [margin + line, .. notes.Take(editor.DescriptionHeight).Select(note => $"{margin}{Faint}{note}{NormalIntensity}")];
        }

        // the name of a parameter as its signature writes it: `Optional ByVal Length As Long` is Length's.
        private static string ParameterNameOf(string written)
        {
            var words = written.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => word is not ("Optional" or "ByVal" or "ByRef" or "ParamArray")).ToList();
            return words.Count > 0 ? words[0].TrimEnd('(', ')') : written;
        }

        // what kind of name an item is, in one character the width of any other: the VBE has an icon for it.
        private static char GlyphOf(CompletionItemKind? kind) => kind switch
        {
            CompletionItemKind.Function => 'ƒ',
            CompletionItemKind.Method => 's',
            CompletionItemKind.Property => 'p',
            CompletionItemKind.Field => 'f',
            CompletionItemKind.Variable => 'v',
            CompletionItemKind.Constant => 'c',
            CompletionItemKind.Enum => 'E',
            CompletionItemKind.EnumMember => 'e',
            CompletionItemKind.Struct => 'T',
            CompletionItemKind.Class => 'C',
            CompletionItemKind.Interface => 'I',
            CompletionItemKind.Module => 'M',
            CompletionItemKind.Folder => 'P',
            CompletionItemKind.Event => '!',
            CompletionItemKind.Keyword => 'k',
            CompletionItemKind.Value => '#',
            CompletionItemKind.Color => '*',
            _ => '·',
        };
    }
}
