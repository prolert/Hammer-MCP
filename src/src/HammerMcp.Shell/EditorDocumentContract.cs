namespace HammerMcp.Shell;

public sealed record EditorDocumentTab(long Window, string Title, string? Path, bool Modified, bool Active);
public sealed record EditorDocumentDialog(long Window, string Title);
public sealed record EditorDocumentSnapshot(int ProcessId, long ProcessStartedUtcTicks, long FrameWindow,
    long MdiWindow, long ActiveWindow, bool DialogBlocked, long? DialogWindow, string? DialogTitle,
    IReadOnlyList<EditorDocumentTab> Tabs);

public sealed class EditorDocumentReadChangedException(string message) : InvalidOperationException(message);

public sealed class EditorDocumentOpenReader(int maxUnstableReads = 5)
{
    private int _unstableReads;
    public EditorDocumentSnapshot? Read(bool dispatchCompleted, IReadOnlyList<EditorDocumentDialog> dialogs, long ownDialog,
        Func<EditorDocumentSnapshot> read)
    {
        EditorDocumentContract.RequireLoadingDialogs(dialogs, ownDialog);
        if (!dispatchCompleted || dialogs.Count != 0) return null;
        try
        {
            var snapshot = read();
            _unstableReads = 0;
            return snapshot;
        }
        catch (EditorDocumentReadChangedException e)
        {
            if (++_unstableReads >= maxUnstableReads)
                throw new InvalidOperationException("The MDI view did not stabilize after bounded read retries; no document command was repeated.", e);
            return null;
        }
    }
}

/// <summary>Pure validation shared by document inspection, preconditions and postconditions; never guesses a path from a filename.</summary>
public static class EditorDocumentContract
{
    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!System.IO.Path.IsPathFullyQualified(path) || path.Any(c => char.IsControl(c) || c is '*' or '?' or '"' or '<' or '>' or '|') ||
            path.Where((c, i) => c == ':' && !(i == 1 && char.IsAsciiLetter(path[0]))).Any() ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !System.IO.Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply an explicit fully qualified .vmf path without wildcards or control characters.");
        return System.IO.Path.GetFullPath(path);
    }

    public static EditorDocumentTab FromTitle(long window, string title, bool active)
    {
        string? path = null;
        // A folder may itself contain '.vmf', and legal filenames may contain ' - '. Match a complete extension plus title suffix.
        for (int end = title.Length; end >= 4; end--)
        {
            if (!title.AsSpan(end - 4, 4).Equals(".vmf", StringComparison.OrdinalIgnoreCase)) continue;
            string suffix = title[end..];
            if (suffix.StartsWith(" *", StringComparison.Ordinal) || suffix.StartsWith('*')) suffix = suffix.TrimStart(' ', '*');
            if (suffix.Length != 0 && !suffix.StartsWith(" - ", StringComparison.Ordinal) && !suffix.StartsWith("- ", StringComparison.Ordinal)) continue;
            try { path = NormalizePath(title[..end]); break; }
            catch (ArgumentException) { }
        }
        return new(window, title, path, title.Contains('*'), active);
    }

    public static EditorDocumentTab? FindUnique(IReadOnlyList<EditorDocumentTab> tabs, string path)
    {
        string requested = NormalizePath(path);
        var matches = tabs.Where(t => t.Path != null && t.Path.Equals(requested, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException("Several open tabs expose the same full path; refusing an ambiguous document operation."),
        };
    }

    public static void RequirePreserved(IReadOnlyList<EditorDocumentTab> before, IReadOnlyList<EditorDocumentTab> after)
    {
        foreach (var old in before)
        {
            var matches = after.Where(t => t.Window == old.Window).ToArray();
            if (matches.Length != 1 || matches[0].Modified != old.Modified ||
                (old.Path == null ? matches[0].Title != old.Title : !string.Equals(matches[0].Path, old.Path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A preexisting tab disappeared, changed path/title or changed its modified marker; document operation is not verified. Nothing will be retried.");
        }
    }

    public static void RequireSameObservation(EditorDocumentSnapshot before, EditorDocumentSnapshot now)
    {
        if (now.DialogBlocked) throw new InvalidOperationException("An editor dialog is open; it was left untouched.");
        RequireSameProcess(before, now);
        if (before.ActiveWindow != now.ActiveWindow || before.Tabs.Count != now.Tabs.Count)
            throw new InvalidOperationException("The active document or open-tab set changed before the command; nothing was dispatched.");
        RequirePreserved(before.Tabs, now.Tabs);
    }

    public static void RequireSameProcess(EditorDocumentSnapshot before, EditorDocumentSnapshot now)
    {
        if (before.ProcessId != now.ProcessId || before.ProcessStartedUtcTicks != now.ProcessStartedUtcTicks ||
            before.FrameWindow != now.FrameWindow || before.MdiWindow != now.MdiWindow)
            throw new InvalidOperationException("The selected editor process or MDI frame changed; refusing to continue.");
    }

    public static void RequireOpenDialogState(EditorDocumentSnapshot before, EditorDocumentSnapshot now, long dialog, bool dispatchPending)
    {
        RequireSameProcess(before, now);
        RequirePreserved(before.Tabs, now.Tabs);
        if (!dispatchPending || !now.DialogBlocked || now.DialogWindow != dialog || now.ActiveWindow != before.ActiveWindow || now.Tabs.Count != before.Tabs.Count)
            throw new InvalidOperationException("The File Open dispatch ended or its editor/tab/dialog changed; no filename confirmation is authorized.");
    }

    public static bool IsOpenComplete(EditorDocumentSnapshot before, EditorDocumentSnapshot now, string path,
        long ownDialog, IReadOnlyList<EditorDocumentDialog> dialogs, bool dispatchCompleted, bool commandAcknowledged)
    {
        RequireSameProcess(before, now);
        RequirePreserved(before.Tabs, now.Tabs);
        RequireLoadingDialogs(dialogs, ownDialog);
        if (dialogs.Count != 0 || now.DialogBlocked || !dispatchCompleted) return false;
        var opened = FindUnique(now.Tabs, path);
        if (opened == null || now.ActiveWindow != opened.Window) return false;
        if (!commandAcknowledged) throw new InvalidOperationException("A new tab appeared but the File Open command timed out; inspect before continuing.");
        if (now.Tabs.Count != before.Tabs.Count + 1 || before.Tabs.Any(t => t.Window == opened.Window))
            throw new InvalidOperationException("File Open did not produce exactly one new tab while preserving the original documents.");
        return true;
    }

    public static void RequireLoadingDialogs(IReadOnlyList<EditorDocumentDialog> dialogs, long ownDialog)
    {
        foreach (var dialog in dialogs)
            // Hammer++ shows this normal progress window after the single File Open confirmation.
            // It is observed only: no message or button action is ever sent to it.
            if (dialog.Window != ownDialog && !dialog.Title.Equals("Loading File", StringComparison.Ordinal))
                throw new InvalidOperationException($"The editor opened '{dialog.Title}' while loading; it was left untouched and will not be confirmed.");
    }
}
