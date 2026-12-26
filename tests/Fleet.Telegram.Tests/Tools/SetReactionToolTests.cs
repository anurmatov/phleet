using System.Reflection;
using System.Text.Json;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Services;
using Fleet.Telegram.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace Fleet.Telegram.Tests.Tools;

/// <summary>
/// U+FE0F handling in <c>set_reaction</c> (#910). The selector is invisible, so these tests spell the
/// emoji that carry it as escapes.
/// </summary>
public sealed class SetReactionToolTests
{
    private readonly List<object> _requests = [];

    [Theory]
    [InlineData("\u2764\uFE0F", "\u2764")]                                         // heart
    [InlineData("\u2764\uFE0F\u200D\U0001F525", "\u2764\u200D\U0001F525")]         // heart on fire
    [InlineData("\U0001F54A\uFE0F", "\U0001F54A")]                                 // dove
    [InlineData("\u270D\uFE0F", "\u270D")]                                         // writing hand
    [InlineData("\u2603\uFE0F", "\u2603")]                                         // snowman
    [InlineData("\U0001F937\u200D\u2642\uFE0F", "\U0001F937\u200D\u2642")]         // man shrugging
    [InlineData("\U0001F937\u200D\u2640\uFE0F", "\U0001F937\u200D\u2640")]         // woman shrugging
    [InlineData(" \u2764\uFE0F\n", "\u2764")]                                      // surrounding whitespace
    [InlineData("\u2764", "\u2764")]                                               // already canonical
    public async Task Emoji_IsSentInTheCanonicalForm(string emoji, string canonical)
    {
        var doc = await ReactAsync(emoji);

        Assert.True(doc.GetProperty("ok").GetBoolean());
        var request = Assert.IsType<SetMessageReactionRequest>(Assert.Single(_requests));
        Assert.Equal(canonical, Assert.IsType<ReactionTypeEmoji>(Assert.Single(request.Reaction)).Emoji);
    }

    [Fact]
    public void AllowedEmoji_NeverContainTheSelector()
    {
        var allowed = (HashSet<string>)typeof(SetReactionTool)
            .GetField("AllowedEmoji", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        Assert.NotEmpty(allowed);
        Assert.DoesNotContain(allowed, e => e.Contains('\uFE0F'));
    }

    [Theory]
    [InlineData("\U0001F98A", "allowlist")]       // fox
    [InlineData("\U0001F98A\uFE0F", "allowlist")]
    [InlineData("\u2600\uFE0F", "allowlist")]     // sun
    [InlineData("\uFE0F", "allowlist")]
    [InlineData("", "required")]
    [InlineData(" \t\n", "required")]
    public async Task UnsupportedOrBlankEmoji_IsRejectedBeforeTelegram(string emoji, string expectedError)
    {
        var doc = await ReactAsync(emoji);

        Assert.False(doc.GetProperty("ok").GetBoolean());
        Assert.Contains(expectedError, doc.GetProperty("error").GetString());
        Assert.Empty(_requests);
    }

    private async Task<JsonElement> ReactAsync(string emoji)
    {
        var bot = new FakeBotClient(req =>
        {
            _requests.Add(req);
            return true;
        });
        var factory = new BotClientFactory(NullLogger<BotClientFactory>.Instance, _ => bot);
        factory.ApplyAgentTokens(new Dictionary<string, string> { ["testagent"] = "tok:agent" });

        var httpContext = new DefaultHttpContext();
        AgentCallerHttp.Set(httpContext, new AgentCaller("testagent", AgentCallerKind.Agent));
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        var tool = new SetReactionTool(factory, accessor, NullLogger<SetReactionTool>.Instance);
        return JsonDocument.Parse(await tool.SetReactionAsync("123", 7, emoji)).RootElement;
    }
}
