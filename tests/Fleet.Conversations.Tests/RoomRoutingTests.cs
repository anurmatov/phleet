using Fleet.Protocol;

namespace Fleet.Conversations.Tests;

/// <summary>Which agents a person's message in a room is for (#877).</summary>
public sealed class RoomRoutingTests
{
    private static readonly string[] Two = ["agent1", "agent2"];

    [Theory]
    [InlineData("@agent1 look at this", "agent1")]
    [InlineData("hey @AGENT1, look", "agent1")]
    [InlineData("(@agent1)", "agent1")]
    [InlineData("@agent2 and @agent1 please", "agent2,agent1")]
    [InlineData("@agent1 @agent1 @Agent1", "agent1")]
    [InlineData("@agent1- look", "agent1")]
    [InlineData("@agent12 is nobody", "")]
    [InlineData("write to someone@agent1 or a.b@agent1.example", "")]
    [InlineData("@agent1@example.com is an address", "")]
    [InlineData("say `@agent1` to call it", "")]
    [InlineData("```\n@agent1\n```", "")]
    [InlineData("~~~\n@agent1 never closed", "")]
    [InlineData("```\n@agent1\n```\n@agent2 run that", "agent2")]
    [InlineData("nobody in particular", "")]
    [InlineData("", "")]
    public void Mentions_decide_and_code_and_addresses_are_not_mentions(string text, string expected) =>
        Assert.Equal(expected, string.Join(',', RoomRouting.Route(text, Two, replyTo: null)));

    [Fact]
    public void A_reply_goes_to_the_agent_it_answers_unless_someone_is_named()
    {
        Assert.Equal(["agent2"], RoomRouting.Route("why?", Two, EventActor.ForAgent("agent2")));
        Assert.Equal(["agent1"], RoomRouting.Route("@agent1 why?", Two, EventActor.ForAgent("agent2")));

        // Answering a person, or an agent that has left, is a message to the room.
        Assert.Empty(RoomRouting.Route("why?", Two, new EventActor(EventActor.User, "agent2", "agent2")));
        Assert.Empty(RoomRouting.Route("why?", Two, EventActor.ForAgent("agent3")));
    }

    [Fact]
    public void The_only_agent_is_meant_and_a_room_without_agents_has_none()
    {
        Assert.Equal(["agent1"], RoomRouting.Route("hello", ["agent1"], replyTo: null));
        Assert.Empty(RoomRouting.Route("hello @agent1", [], replyTo: null));
    }
}
