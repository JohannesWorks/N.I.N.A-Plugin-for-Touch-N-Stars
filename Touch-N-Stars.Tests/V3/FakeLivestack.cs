using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NINA.Plugin.Interfaces;
using NINA.Plugin.Livestack.LivestackDockables;
using NINA.Plugin.Messaging;
using NINA.Profile.Interfaces;

// The names Livestack's public types have
namespace NINA.Plugin.Livestack
{
    public static class LivestackMediator
    {
        public static LivestackDockable? LiveStackDockable { get; set; }
    }
}

namespace NINA.Plugin.Livestack.LivestackDockables
{
    public sealed class StartCommand
    {
        public bool IsRunning { get; set; }
        public bool IsCancellationRequested { get; set; }
    }

    public sealed class RemoveCommand(LivestackDockable owner)
    {
        /// <summary>For those that are to come: the button is busy.</summary>
        public bool Ignores { get; set; }

        public async Task ExecuteAsync(object tab)
        {
            while (((StackTab)tab).Locked) await Task.Delay(5);
            if (!Ignores) owner.Tabs.Remove((StackTab)tab);
        }
    }

    public sealed class LivestackDockable
    {
        public LivestackDockable() => RemoveTabCommand = new RemoveCommand(this);

        public StartCommand StartLiveStackCommand { get; } = new();
        public RemoveCommand RemoveTabCommand { get; }
        public ObservableCollection<StackTab> Tabs { get; } = new();
    }

    public abstract class StackTab
    {
        private static readonly byte[] Pixels = new byte[64 * 32 * 2];

        public string Target { get; set; } = "";
        public string Filter { get; set; } = "";
        public bool Locked { get; set; }
        public BitmapSource? StackImage { get; set; }

        public void Render()
        {
            if (TouchNStars.Tests.V3.Rendering.Missing != null) return;
            BitmapSource image = BitmapSource.Create(64, 32, 96, 96, PixelFormats.Gray16, null, Pixels, 64 * 2);
            image.Freeze();
            StackImage = image;
        }
    }

    public sealed class LiveStackTab : StackTab
    {
        public int StackCount { get; set; }
    }

    public sealed class ColorCombinationTab : StackTab
    {
        private readonly LiveStackTab red, green, blue;

        public ColorCombinationTab(IProfileService profile, LiveStackTab red, LiveStackTab green, LiveStackTab blue, bool channelsAlreadyAligned = false)
        {
            Target = red.Target;
            Filter = "RGB";
            this.red = red;
            this.green = green;
            this.blue = blue;
            AreAligned = channelsAlreadyAligned;
        }

        /// <summary>For all of them, as the plugin makes new ones.</summary>
        public static bool Fails { get; set; }

        /// <summary>While the picture is made.</summary>
        public static Action? Meanwhile { get; set; }
        public bool AreAligned { get; }
        public int Refreshes { get; private set; }
        public int StackCountRed { get; private set; }
        public int StackCountGreen { get; private set; }
        public int StackCountBlue { get; private set; }
        public bool NeedsRefresh { get; set; } = true;

        public Task Refresh(CancellationToken token)
        {
            Refreshes++;
            StackCountRed = red.StackCount;
            StackCountGreen = green.StackCount;
            StackCountBlue = blue.StackCount;
            if (Fails) return Task.CompletedTask;
            Render();
            Action? meanwhile = Meanwhile;
            Meanwhile = null;
            meanwhile?.Invoke();
            NeedsRefresh = false;
            return Task.CompletedTask;
        }
    }
}

namespace TouchNStars.Tests.V3
{
    /// <summary>Livestack's window on NINA's own broker. Static like the plugin itself, so its tests run alone.</summary>
    internal sealed class FakeLivestack : ISubscriber
    {
        public FakeLivestack(MessageBroker broker)
        {
            ColorCombinationTab.Fails = false;
            ColorCombinationTab.Meanwhile = null;
            NINA.Plugin.Livestack.LivestackMediator.LiveStackDockable = Dockable;
            broker.Subscribe("Livestack_LivestackDockable_StartLiveStack", this);
            broker.Subscribe("Livestack_LivestackDockable_StopLiveStack", this);
        }

        public LivestackDockable Dockable { get; } = new();
        public bool IsDeaf { get; set; }

        /// <summary>It works off a frame before it stops.</summary>
        public bool IsBusy { get; set; }
        public int Starts { get; private set; }

        public Task OnMessageReceived(IMessage message)
        {
            if (IsDeaf) return Task.CompletedTask;
            StartCommand start = Dockable.StartLiveStackCommand;
            if (message.Topic.EndsWith("StartLiveStack"))
            {
                Starts++;
                start.IsRunning = true;
            }
            else if (IsBusy) start.IsCancellationRequested = true;
            else start.IsRunning = false;
            return Task.CompletedTask;
        }

        public LiveStackTab Stack(string filter, int count, string target = "M 31")
        {
            var tab = new LiveStackTab { Target = target, Filter = filter, StackCount = count };
            tab.Render();
            Dockable.Tabs.Add(tab);
            return tab;
        }

        public ColorCombinationTab? Color => Dockable.Tabs.OfType<ColorCombinationTab>().SingleOrDefault();
    }
}
