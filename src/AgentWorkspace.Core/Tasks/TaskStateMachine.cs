namespace AgentWorkspace.Core.Tasks;

public static class TaskStateMachine
{
    private static readonly Dictionary<TaskState, TaskState[]> Legal = new()
    {
        [TaskState.Created] = [TaskState.Queued, TaskState.WaitingForDependency, TaskState.Cancelled],
        [TaskState.WaitingForDependency] = [TaskState.Queued, TaskState.Cancelled, TaskState.Failed, TaskState.Paused],
        [TaskState.Queued] = [TaskState.Running, TaskState.Cancelled, TaskState.Paused, TaskState.WaitingForDependency, TaskState.Failed],
        [TaskState.Running] = [TaskState.Queued, TaskState.WaitingForApproval, TaskState.WaitingForInput, TaskState.Review, TaskState.Completed, TaskState.Failed, TaskState.Cancelled, TaskState.Interrupted],
        [TaskState.WaitingForApproval] = [TaskState.Queued, TaskState.Running, TaskState.Failed, TaskState.Cancelled, TaskState.Interrupted, TaskState.Completed],
        [TaskState.WaitingForInput] = [TaskState.Queued, TaskState.Running, TaskState.Failed, TaskState.Cancelled, TaskState.Interrupted],
        [TaskState.Review] = [TaskState.Completed, TaskState.Failed, TaskState.Cancelled, TaskState.Queued],
        [TaskState.Paused] = [TaskState.Queued, TaskState.WaitingForDependency, TaskState.Cancelled],
        // Explicit retry / recovery decisions only:
        [TaskState.Failed] = [TaskState.Queued, TaskState.WaitingForDependency],
        [TaskState.Interrupted] = [TaskState.Queued, TaskState.WaitingForDependency, TaskState.Cancelled, TaskState.Failed, TaskState.Completed],
        [TaskState.Cancelled] = [TaskState.Queued, TaskState.WaitingForDependency],
        [TaskState.Completed] = [],
    };

    public static bool CanTransition(TaskState from, TaskState to) => Legal.TryGetValue(from, out var next) && next.Contains(to);

    public static bool IsTerminal(TaskState s) => s is TaskState.Completed or TaskState.Failed or TaskState.Cancelled or TaskState.Interrupted;

    /// <summary>States in which a provider turn is (or may be) live.</summary>
    public static IReadOnlyCollection<TaskState> ActiveStates { get; } = [TaskState.Running, TaskState.WaitingForApproval, TaskState.WaitingForInput];

    /// <summary>Whether <paramref name="s"/> is one of the <see cref="ActiveStates"/>.</summary>
    public static bool IsActive(TaskState s) => ActiveStates.Contains(s);

    public static IReadOnlyDictionary<TaskState, TaskState[]> Transitions => Legal;
}

public sealed class IllegalTransitionException(string taskId, TaskState from, TaskState to)
    : InvalidOperationException($"Illegal task transition {from} -> {to} for {taskId}.")
{
    public TaskState From { get; } = from;
    public TaskState To { get; } = to;
}

public static class DependencyGraph
{
    /// <summary>Returns a cycle (as a list of task IDs) if adding <paramref name="newId"/> with <paramref name="dependsOn"/> would create one; otherwise null.</summary>
    public static IReadOnlyList<string>? FindCycle(IReadOnlyDictionary<string, IReadOnlyList<string>> edges, string newId, IReadOnlyList<string> dependsOn)
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>(edges) { [newId] = dependsOn };
        var state = new Dictionary<string, int>();
        var stack = new List<string>();
        IReadOnlyList<string>? Visit(string n)
        {
            if (state.TryGetValue(n, out var s))
            {
                if (s == 1) { var i = stack.IndexOf(n); return stack.Skip(i).Append(n).ToList(); }
                return null;
            }
            state[n] = 1; stack.Add(n);
            if (graph.TryGetValue(n, out var deps))
                foreach (var d in deps) { var c = Visit(d); if (c != null) return c; }
            stack.RemoveAt(stack.Count - 1); state[n] = 2;
            return null;
        }
        return Visit(newId);
    }
}
