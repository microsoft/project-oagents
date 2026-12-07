using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Oagents.Generators;

/// <summary>
/// Registers the event types, subscriptions and schedules that an assembly declares with attributes, in a class that
/// <c>[assembly: OagentsRegistrations]</c> names, for the Oagents runtime to add to its options.
/// </summary>
/// <remarks>
/// It registers the payload types with <c>[EventType]</c> that the assembly declares, and those its agents handle from
/// other assemblies, each with the JSON context that lists it; the subscriptions of its agents' <c>[Subscribe]</c>s; and
/// the schedules of their <c>[Schedule]</c>s.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class RegistrationsGenerator : IIncrementalGenerator
{
    /// <summary>The names of the generator's steps, which its tests track.</summary>
    internal static class Steps
    {
        public const string EventTypes = nameof(EventTypes);
        public const string JsonContexts = nameof(JsonContexts);
        public const string Agents = nameof(Agents);
        public const string Subscriptions = nameof(Subscriptions);
        public const string Schedules = nameof(Schedules);
        public const string Registrations = nameof(Registrations);
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var target = context.CompilationProvider.Select(static (compilation, _) => new Target(
            compilation.GetTypeByMetadataName("Oagents.Hosting.IOagentsRegistrations") is not null && OagentsSymbols.From(compilation) is not null,
            RegistrationsWriter.ClassName(compilation.AssemblyName)));

        var eventTypes = context.SyntaxProvider
            .ForAttributeWithMetadataName("Oagents.EventTypeAttribute", static (_, _) => true, Declarations.EventType)
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .WithTrackingName(Steps.EventTypes);

        var jsonContexts = context.SyntaxProvider
            .ForAttributeWithMetadataName("System.Text.Json.Serialization.JsonSerializableAttribute", static (node, _) => node is ClassDeclarationSyntax, Declarations.JsonContext)
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .WithTrackingName(Steps.JsonContexts);

        var agents = context.SyntaxProvider
            .ForAttributeWithMetadataName("Oagents.AgentAttribute", static (node, _) => node is ClassDeclarationSyntax, Declarations.Agent)
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .WithTrackingName(Steps.Agents);

        var subscriptions = context.SyntaxProvider
            .ForAttributeWithMetadataName("Oagents.SubscribeAttribute", static (_, _) => true, Declarations.Subscriptions)
            .WithTrackingName(Steps.Subscriptions);

        var schedules = context.SyntaxProvider
            .ForAttributeWithMetadataName("Oagents.ScheduleAttribute", static (_, _) => true, Declarations.Schedules)
            .WithTrackingName(Steps.Schedules);

        var registrations = target
            .Combine(eventTypes.Collect())
            .Combine(jsonContexts.Collect())
            .Combine(agents.Collect())
            .Combine(subscriptions.Collect())
            .Combine(schedules.Collect())
            .Select(static (input, _) => Registrations.Build(
                input.Left.Left.Left.Left.Left, input.Left.Left.Left.Left.Right, input.Left.Left.Left.Right, input.Left.Left.Right, input.Left.Right, input.Right))
            .WithTrackingName(Steps.Registrations);

        // Every compilation with the runtime has registrations, even with nothing to register: the runtime can then tell an
        // assembly of agents that the generator didn't build. One without, such as one with only payloads, registers nothing.
        context.RegisterSourceOutput(registrations, static (context, model) =>
        {
            if (model.Target.HasRuntime)
            {
                context.AddSource("OagentsRegistrations.g.cs", RegistrationsWriter.Write(model));
            }
        });

        // The diagnostics go to the compilation's syntax trees, whose #pragma directives and severities apply to them; the
        // registrations' source stays cached when only the compilation changes.
        var diagnostics = registrations.Select(static (model, _) => model.Target.HasRuntime ? model.Diagnostics : EquatableArray<DiagnosticInfo>.Empty);
        context.RegisterSourceOutput(diagnostics.Combine(context.CompilationProvider), static (context, input) =>
        {
            foreach (var diagnostic in input.Left)
            {
                context.ReportDiagnostic(diagnostic.ToDiagnostic(input.Right));
            }
        });
    }
}
