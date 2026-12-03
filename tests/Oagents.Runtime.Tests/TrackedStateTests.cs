using System.Reflection;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests;

/// <summary>The state that agents get counts each change, and nothing else, so containment knows when a handler changed state.</summary>
public sealed class TrackedStateTests
{
    public static TheoryData<string, string[]> Collections => new()
    {
        { nameof(IDurableValue<string>), ["set_Value"] },
        { nameof(IDurableDictionary<string, string>), ["set_Item", "Add", "Add", "Clear", "Remove", "Remove"] },
        { nameof(IDurableList<string>), ["set_Item", "Add", "AddRange", "Clear", "Insert", "Remove", "RemoveAt"] },
        { nameof(IDurableQueue<string>), ["Clear", "Dequeue", "Enqueue", "TryDequeue"] },
        { nameof(IDurableSet<string>), ["Add", "Add", "Add", "Clear", "ExceptWith", "IntersectWith", "Remove", "SymmetricExceptWith", "UnionWith"] },
        { nameof(IDurableLog<string>), ["Append", "BeginDraft", "Clear", "Seal", "TrimBefore"] },
        { nameof(IDurableLogDraft<string>), ["Abandon", "Dispose", "Write"] },
    };

    [Theory]
    [MemberData(nameof(Collections))]
    public void EveryChangeCountsAndNothingElseDoes(string collection, string[] changes)
    {
        var (contract, tracked) = Track(collection);
        var counted = new List<string>();
        // Reflection can't pass a span, so a draft's Commit has a test of its own.
        foreach (var method in Members(contract).Where(method => !method.GetParameters().Any(parameter => parameter.ParameterType.IsByRefLike)))
        {
            var before = tracked.Changes.Count;
            method.Invoke(tracked.Collection, [.. method.GetParameters().Select(Default)]);
            if (tracked.Changes.Count != before)
            {
                counted.Add(method.Name);
            }
        }

        Assert.Equal(changes.Order(StringComparer.Ordinal), counted.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CommittingADraftCountsAndDisposingAClosedOneDoesnt()
    {
        var changes = new StateChanges();
        var draft = new TrackedLogDraft<string>(new DraftStub<string>(), changes);
        draft.Commit("a", "b");
        Assert.Equal(1, changes.Count);

        var closed = new TrackedLogDraft<string>(new DraftStub<string> { IsOpen = false }, changes);
        closed.Dispose();
        Assert.Equal(1, changes.Count);
    }

    [Fact]
    public void AChangeThatChangesNothingDoesntCount()
    {
        var changes = new StateChanges();
        var set = new TrackedSet<string>(Stub.Of<IDurableSet<string>>(answer: false), changes);
        var dictionary = new TrackedDictionary<string, string>(Stub.Of<IDurableDictionary<string, string>>(answer: false), changes);
        var queue = new TrackedQueue<string>(Stub.Of<IDurableQueue<string>>(answer: false), changes);

        Assert.False(set.Add("a"));
        Assert.False(set.Remove("a"));
        Assert.False(dictionary.Remove("a"));
        Assert.False(queue.TryDequeue(out _));
        Assert.Equal(0, changes.Count);
    }

    [Fact]
    public void AChangeThatThrowsCounts()
    {
        // A collection that changes item by item can journal some before it throws.
        var changes = new StateChanges();
        var list = new TrackedList<string>(Stub.Of<IDurableList<string>>(throws: true), changes);
        var set = new TrackedSet<string>(Stub.Of<IDurableSet<string>>(throws: true), changes);
        Assert.Throws<InvalidOperationException>(() => list.AddRange(["a", "b"]));
        Assert.Throws<InvalidOperationException>(() => set.UnionWith(["a", "b"]));
        Assert.Throws<InvalidOperationException>(() => set.Remove("a"));
        Assert.Equal(3, changes.Count);
    }

    [Fact]
    public void SettingAValueCountsWhateverItHeldAndGettingStateDoesnt()
    {
        var manager = new StateManagerStub();
        var state = new AgentState(manager);
        for (var get = 0; get < 3; get++)
        {
            state.GetOrAddValue<List<string>>("items");
            state.GetOrAddList<string>("list");
        }

        Assert.Equal(0, state.Changes.Count);

        // A list changed in place and set again is the same object, but the journal writes it again.
        var items = state.GetOrAddValue<List<string>>("items");
        items.Value = ["seed"];
        var held = items.Value;
        held.Add("x");
        items.Value = held;
        Assert.Equal(2, state.Changes.Count);
        Assert.Same(manager.Values["items"], ((TrackedValue<List<string>>)items).Inner);
    }

    // Every method of an interface and of the interfaces it extends, property accessors included.
    private static IEnumerable<MethodInfo> Members(Type contract) =>
        new[] { contract }.Concat(contract.GetInterfaces()).SelectMany(type => type.GetMethods());

    private static object? Default(ParameterInfo parameter)
    {
        var type = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType;
        return type == typeof(string) ? "a" : type.IsValueType && !type.IsByRefLike ? Activator.CreateInstance(type) : null;
    }

    private static (Type Contract, (object Collection, StateChanges Changes) Tracked) Track(string collection)
    {
        var changes = new StateChanges();
        return collection switch
        {
            nameof(IDurableValue<string>) => (typeof(IDurableValue<string>), (new TrackedValue<string>(Stub.Of<IDurableValue<string>>(), changes), changes)),
            nameof(IDurableDictionary<string, string>) => (
                typeof(IDurableDictionary<string, string>),
                (new TrackedDictionary<string, string>(Stub.Of<IDurableDictionary<string, string>>(), changes), changes)),
            nameof(IDurableList<string>) => (typeof(IDurableList<string>), (new TrackedList<string>(Stub.Of<IDurableList<string>>(), changes), changes)),
            nameof(IDurableQueue<string>) => (typeof(IDurableQueue<string>), (new TrackedQueue<string>(Stub.Of<IDurableQueue<string>>(), changes), changes)),
            nameof(IDurableSet<string>) => (typeof(IDurableSet<string>), (new TrackedSet<string>(Stub.Of<IDurableSet<string>>(), changes), changes)),
            nameof(IDurableLog<string>) => (typeof(IDurableLog<string>), (new TrackedLog<string>(Stub.Of<IDurableLog<string>>(), changes), changes)),
            _ => (typeof(IDurableLogDraft<string>), (new TrackedLogDraft<string>(new DraftStub<string>(), changes), changes)),
        };
    }

    /// <summary>
    /// A collection that does nothing, and answers each question with <c>answer</c>, or a default: what the tracked
    /// collection does with it is all the test looks at.
    /// </summary>
    public class Stub : DispatchProxy
    {
        private bool _answer = true;
        private bool _throws;

        public static T Of<T>(bool answer = true, bool throws = false)
            where T : class
        {
            var stub = DispatchProxy.Create<T, Stub>();
            ((Stub)(object)stub)._answer = answer;
            ((Stub)(object)stub)._throws = throws;
            return stub;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_throws)
            {
                throw new InvalidOperationException($"{targetMethod!.Name} fails.");
            }

            var type = targetMethod!.ReturnType;
            if (type == typeof(bool))
            {
                return _answer;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDurableLogDraft<>))
            {
                return Activator.CreateInstance(typeof(DraftStub<>).MakeGenericType(type.GetGenericArguments()));
            }

            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    /// <summary>A state manager whose values hold what they're set to, and whose other state does nothing.</summary>
    public sealed class StateManagerStub : IDurableStateManager
    {
        public Dictionary<string, object> Values { get; } = new(StringComparer.Ordinal);

        public TState GetOrAddState<TState>(string name)
            where TState : class
        {
            if (Values.TryGetValue(name, out var existing))
            {
                return (TState)existing;
            }

            var type = typeof(TState);
            object state = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDurableValue<>)
                ? Activator.CreateInstance(typeof(ValueStub<>).MakeGenericType(type.GetGenericArguments()))!
                : typeof(Stub).GetMethod(nameof(Stub.Of))!.MakeGenericMethod(type).Invoke(null, [true, false])!;
            Values[name] = state;
            return (TState)state;
        }

        public bool TryGetState<TState>(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TState? state)
            where TState : class
        {
            state = Values.GetValueOrDefault(name) as TState;
            return state is not null;
        }

        public ValueTask WriteStateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    public sealed class ValueStub<T> : IDurableValue<T>
    {
        public T? Value { get; set; }
    }

    /// <summary>A draft that does nothing; a proxy can't take its span.</summary>
    public sealed class DraftStub<T> : IDurableLogDraft<T>
    {
        public LogDraftId Id { get; }

        public bool IsOpen { get; init; } = true;

        public int Count => 0;

        public void Abandon(string? message = null)
        {
        }

        public long Commit(params ReadOnlySpan<T> entries) => 0;

        public void Dispose()
        {
        }

        public void Write(T item)
        {
        }
    }
}
