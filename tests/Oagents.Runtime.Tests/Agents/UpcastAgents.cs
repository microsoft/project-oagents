using System.Globalization;
using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Agents;

public static class PaymentTypes
{
    public const string TakenV1 = "com.contoso.payments.taken.v1";
    public const string TakenV2 = "com.contoso.payments.taken.v2";
    public const string TakenV3 = "com.contoso.payments.taken.v3";
}

// Three versions of one event's payload, each upcast from the one before it, which the Oagents source generator registers
// with the agents that handle a later version.
[EventType(PaymentTypes.TakenV1)]
public sealed record PaymentTakenV1(string OrderId, int Cents);

[EventType(PaymentTypes.TakenV2)]
public sealed record PaymentTakenV2(string OrderId, decimal Amount) : IUpcastFrom<PaymentTakenV1, PaymentTakenV2>
{
    // A refund isn't a payment: the upcaster refuses it, as a type's own checks would.
    public static PaymentTakenV2 Upcast(PaymentTakenV1 previous) =>
        previous.Cents < 0
            ? throw new ArgumentOutOfRangeException(nameof(previous), "A payment can't be negative.")
            : new(previous.OrderId, previous.Cents / 100m);
}

[EventType(PaymentTypes.TakenV3)]
public sealed record PaymentTaken(string OrderId, decimal Amount, string Currency) : IUpcastFrom<PaymentTakenV2, PaymentTaken>
{
    static PaymentTaken IUpcastFrom<PaymentTakenV2, PaymentTaken>.Upcast(PaymentTakenV2 previous) => new(previous.OrderId, previous.Amount, "EUR");
}

[JsonSerializable(typeof(PaymentTakenV1))]
[JsonSerializable(typeof(PaymentTakenV2))]
[JsonSerializable(typeof(PaymentTaken))]
public sealed partial class PaymentsJsonContext : JsonSerializerContext;

public interface IPaymentsProbe : IGrainWithStringKey
{
    /// <summary>Each payment handled: the version that handled it, the payment, and the type of the event it came in.</summary>
    Task<string[]> GetTakenAsync();
}

public interface ICashierProbe : IPaymentsProbe;

public interface ITillProbe : IPaymentsProbe;

public interface IDrawerProbe : IPaymentsProbe;

/// <summary>
/// Takes payments in their latest version: the earlier versions' events reach it upcast. Its handler fails orders whose ids
/// start with <c>fail-</c> before it changes state, and <c>dirty-</c> after, and the test cluster gives it one attempt.
/// </summary>
[Agent("cashier")]
public sealed class CashierAgent(AgentContext context) : Agent(context), IHandle<PaymentTaken>, ICashierProbe
{
    private readonly IDurableList<string> _taken = context.State.GetOrAddList<string>("taken");

    public ValueTask HandleAsync(PaymentTaken payment, EventContext context)
    {
        if (payment.OrderId.StartsWith("fail-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Can't take the payment for {payment.OrderId}.");
        }

        _taken.Add(Payments.Describe("v3", payment.OrderId, payment.Amount, payment.Currency, context));
        return payment.OrderId.StartsWith("dirty-", StringComparison.Ordinal)
            ? throw new InvalidOperationException($"Took the payment for {payment.OrderId}, then failed.")
            : ValueTask.CompletedTask;
    }

    public Task<string[]> GetTakenAsync() => Task.FromResult(_taken.ToArray());
}

/// <summary>Takes payments in their second version and in their third: a first version's event goes to the second's handler.</summary>
[Agent("till")]
public sealed class TillAgent(AgentContext context) : Agent(context), IHandle<PaymentTakenV2>, IHandle<PaymentTaken>, ITillProbe
{
    private readonly IDurableList<string> _taken = context.State.GetOrAddList<string>("taken");

    public ValueTask HandleAsync(PaymentTakenV2 payment, EventContext context)
    {
        _taken.Add(Payments.Describe("v2", payment.OrderId, payment.Amount, currency: null, context));
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(PaymentTaken payment, EventContext context)
    {
        _taken.Add(Payments.Describe("v3", payment.OrderId, payment.Amount, payment.Currency, context));
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetTakenAsync() => Task.FromResult(_taken.ToArray());
}

/// <summary>Takes payments in their latest version, and any other event as its envelope.</summary>
[Agent("drawer")]
public sealed class DrawerAgent(AgentContext context) : Agent(context), IHandle<PaymentTaken>, IHandle<AgentEvent>, IDrawerProbe
{
    private readonly IDurableList<string> _taken = context.State.GetOrAddList<string>("taken");

    public ValueTask HandleAsync(PaymentTaken payment, EventContext context)
    {
        _taken.Add(Payments.Describe("v3", payment.OrderId, payment.Amount, payment.Currency, context));
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(AgentEvent @event, EventContext context)
    {
        _taken.Add($"envelope {@event.Type}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetTakenAsync() => Task.FromResult(_taken.ToArray());
}

internal static class Payments
{
    public static string Describe(string version, string orderId, decimal amount, string? currency, EventContext context) =>
        string.Create(CultureInfo.InvariantCulture, $"{version} {orderId} {amount} {currency ?? "-"} from {context.Event.Type}");
}
