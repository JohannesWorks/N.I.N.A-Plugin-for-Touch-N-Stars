using NINA.Plugin.Interfaces;
using TouchNStars.Utility;
using Xunit;

namespace TouchNStars.Tests.V3;

[Collection(MediatorsCollection.Name)]
public sealed class NinaApiPortTests
{
    [Fact]
    public async Task The_port_is_the_one_the_ninaAPI_names_now_and_none_when_it_does_not_answer()
    {
        ISubscriber? subscriber = null;
        string? named = null;
        IMessageBroker broker = InterfaceFake.Create<IMessageBroker>((method, args) =>
        {
            if (method.Name == "Subscribe") subscriber = (ISubscriber)args![1]!;
            if (method.Name == "Publish" && ((IMessage)args![0]!).Topic == "AdvancedAPI.RequestPort" && named != null)
            {
                return subscriber!.OnMessageReceived(new PortMessage("AdvancedAPI.Port", named));
            }
            return null;
        });
        using var scope = new MediatorsScope(broker);
        using var communicator = new Communicator();

        Assert.Null(await communicator.AskPort());
        named = "1889";
        Assert.Equal(1889, await communicator.AskPort());
        named = "-1";
        Assert.Equal(-1, await communicator.AskPort());
        named = null;
        Assert.Null(await communicator.AskPort());
        // It is static, and this its default
        named = "1888";
        await communicator.AskPort();
    }
}
