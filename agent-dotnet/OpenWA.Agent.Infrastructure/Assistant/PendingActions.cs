using System.Text.RegularExpressions;

namespace OpenWA.Agent.Infrastructure.Assistant;

/// <summary>
/// An action the assistant proposed: Preview is built by the code from checked data (never the model's words),
/// Execute runs only after the owner's "sì".
/// </summary>
public sealed record ProposedAction(string Name, ToolLevel Level, string Preview, Func<Func<string, Task>, CancellationToken, Task> Execute);

/// <summary>The one action waiting for the owner's "sì" or "no". Any other message cancels it.</summary>
public sealed partial class PendingActions
{
    public static readonly TimeSpan ConfirmFor = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private ProposedAction? _action;
    private DateTimeOffset _expires;

    public PendingActions(TimeProvider clock) => _clock = clock;

    public void Set(ProposedAction action)
    {
        lock (_lock) (_action, _expires) = (action, _clock.GetUtcNow() + ConfirmFor);
    }

    /// <summary>The waiting action, if still valid.</summary>
    public ProposedAction? Current
    {
        get
        {
            lock (_lock)
            {
                if (_action is not null && _clock.GetUtcNow() > _expires) _action = null;
                return _action;
            }
        }
    }

    /// <summary>Removes the action if it is still the one waiting: true only once.</summary>
    public bool Take(ProposedAction action)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_action, action)) return false;
            _action = null;
            return true;
        }
    }

    public ProposedAction? Clear()
    {
        lock (_lock)
        {
            var a = _action;
            _action = null;
            return a;
        }
    }

    /// <summary>true for "sì", false for "no", null for anything else.</summary>
    public static bool? YesNo(string text) => YesRx().IsMatch(text) ? true : NoRx().IsMatch(text) ? false : null;

    [GeneratedRegex(@"^\s*(?:s[iì]|ok|okay|procedi|conferma|confermo|vai|certo)\s*[.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex YesRx();

    [GeneratedRegex(@"^\s*(?:no|annulla|lascia\s+stare|non\s+farlo|stop)\s*[.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NoRx();
}
