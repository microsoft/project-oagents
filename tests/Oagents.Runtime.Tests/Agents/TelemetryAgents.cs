using Oagents.Runtime.Tests.Hosting;

namespace Oagents.Runtime.Tests.Agents;

/// <summary>
/// Passes a reminder along a path of hops: a note <c>b,c</c> goes on to hop <c>b</c> with the note <c>c</c>, which goes on to
/// hop <c>c</c> with an empty note, which ends the path; and the note <see cref="Again"/> sends one event, in its envelope, to
/// the hop <c>{key}-again</c> twice, and to the hop <c>{key}-also</c>. It reports each event it handles, outside its state,
/// which it has none of.
/// </summary>
[Agent("hop")]
public sealed class HopAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>
{
    public const string Again = "again";

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        hooks.Hops.Enqueue((Context.Id.Key, context.Event));
        if (reminder.Note == Again)
        {
            var again = AgentEvent.Create($"{context.Event.Id}-again", EventTypes.Reminded, Context.Source, new Reminded(string.Empty), TestJsonContext.Default.Reminded);
            context.Send(new AgentId("hop", $"{Context.Id.Key}-again"), again);
            context.Send(new AgentId("hop", $"{Context.Id.Key}-again"), again);
            context.Send(new AgentId("hop", $"{Context.Id.Key}-also"), again);
        }
        else if (reminder.Note.Length > 0)
        {
            var path = reminder.Note.Split(',', 2);
            context.Send(new AgentId("hop", path[0]), new Reminded(path.Length > 1 ? path[1] : string.Empty));
        }

        return ValueTask.CompletedTask;
    }
}
