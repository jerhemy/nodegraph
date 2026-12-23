using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Nodecraft.Generators
{
    internal static class Diagnostics
    {
        private const string Category = "Nodecraft";

        public static readonly DiagnosticDescriptor NodeMustBePartial = new(
            "DN0001", "Node class must be partial",
            "Node class '{0}' must be declared partial", Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidBaseType = new(
            "DN0002", "Node class must derive from NodeBase or TriggerBase",
            "Node class '{0}' must derive from Nodecraft.Abstractions.NodeBase or Nodecraft.Abstractions.TriggerBase",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor PortMustBePartial = new(
            "DN0003", "Port property must be a partial declaration",
            "Port property '{0}' must be an instance 'partial' property declaration without a body; Nodecraft generates its implementation",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor DuplicateName = new(
            "DN0004", "Duplicate port or parameter name",
            "{0} name '{1}' is used more than once on node '{2}'", Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor MultiplePrimary = new(
            "DN0005", "More than one primary input",
            "Node '{0}' marks more than one input as Primary", Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidTypeId = new(
            "DN0006", "Invalid node type id",
            "Node type id '{0}' is invalid; use lowercase dot-separated segments such as 'http.request' (version must be 1 or more)",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor UnsupportedClassShape = new(
            "DN0007", "Node class can't be nested, generic or abstract",
            "Node class '{0}' can't be nested, generic or abstract", Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor TriggerPorts = new(
            "DN0008", "Triggers can't declare input or output ports",
            "Trigger '{0}' can't declare [Input] or [Output] properties; triggers emit items on their 'fired' output through ITriggerContext.FireAsync",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor NeedsSetter = new(
            "DN0009", "Parameter and credential properties need a set accessor",
            "Property '{0}' must be a non-partial instance property with a 'set' accessor (not 'init')",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor ListenerShape = new(
            "DN0010", "Run listener class must implement IRunListener",
            "Run listener class '{0}' must implement Nodecraft.Abstractions.IRunListener and can't be nested, generic or abstract",
            Category, DiagnosticSeverity.Error, true);

        public static readonly DiagnosticDescriptor InvalidListenerId = new(
            "DN0011", "Invalid run listener id",
            "Run listener id '{0}' is invalid; use lowercase dot-separated segments such as 'slack.results'",
            Category, DiagnosticSeverity.Error, true);

        private static readonly Dictionary<string, DiagnosticDescriptor> ById = new[]
        {
            NodeMustBePartial, InvalidBaseType, PortMustBePartial, DuplicateName, MultiplePrimary,
            InvalidTypeId, UnsupportedClassShape, TriggerPorts, NeedsSetter, ListenerShape, InvalidListenerId,
        }.ToDictionary(d => d.Id);

        public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params string[] args) =>
            new(descriptor.Id, args.ToEquatableArray(), LocationInfo.From(location));

        public static Diagnostic ToDiagnostic(DiagnosticInfo info) =>
            Diagnostic.Create(ById[info.Id], info.Location?.ToLocation(), info.Args.Cast<object>().ToArray());
    }
}
