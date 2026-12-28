namespace NodeGraph.Abstractions.Tests;

public class PortTypeTests
{
    public static TheoryData<PortType, PortType, ConnectionCompatibility> Cases => new()
    {
        { PortType.String, PortType.String, ConnectionCompatibility.Compatible },
        { PortType.Number, PortType.Any, ConnectionCompatibility.Compatible },
        { PortType.ObjectOf("A"), PortType.Json, ConnectionCompatibility.Compatible },
        { PortType.Integer, PortType.Number, ConnectionCompatibility.Compatible },
        { PortType.Number, PortType.Integer, ConnectionCompatibility.Incompatible },
        { PortType.Boolean, PortType.String, ConnectionCompatibility.Converted },
        { PortType.String, PortType.ListOf(PortType.String), ConnectionCompatibility.Converted },
        { PortType.ListOf(PortType.Integer), PortType.ListOf(PortType.Number), ConnectionCompatibility.Compatible },
        { PortType.ObjectOf("A"), PortType.ObjectOf("B"), ConnectionCompatibility.Warning },
        { PortType.ObjectOf("A"), PortType.ObjectOf(), ConnectionCompatibility.Compatible },
        { PortType.Json, PortType.Integer, ConnectionCompatibility.RuntimeChecked },
        { PortType.Binary, PortType.String, ConnectionCompatibility.Incompatible },
        { PortType.Named("ai.chat-message"), PortType.Named("ai.chat-message"), ConnectionCompatibility.Compatible },
        { PortType.Named("ai.chat-message"), PortType.Named("ai.tool"), ConnectionCompatibility.Incompatible },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Connection_rules(PortType from, PortType to, ConnectionCompatibility expected) =>
        Assert.Equal(expected, PortType.Check(from, to));
}
