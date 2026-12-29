using Hako.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Hako;

/// <summary>Computer and server icons for the sides a mod runs on.</summary>
public sealed partial class ModSidesView : UserControl
{
    private ModSides _sides;

    public ModSidesView()
    {
        InitializeComponent();
        var client = HakoStrings.Get("ContentSideClient");
        var server = HakoStrings.Get("ContentSideServer");
        ToolTipService.SetToolTip(ClientSlot, client);
        ToolTipService.SetToolTip(ServerSlot, server);
        AutomationProperties.SetName(ClientIcon, client);
        AutomationProperties.SetName(ServerIcon, server);
    }

    public ModSides Sides
    {
        get => _sides;
        set
        {
            _sides = value;
            ClientSlot.Visibility = value.Client ? Visibility.Visible : Visibility.Collapsed;
            ServerSlot.Visibility = value.Server ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
