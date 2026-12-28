using Hako.Core.Minecraft;
using Microsoft.UI.Xaml.Controls;

namespace Hako;

internal static class CatalogCategories
{
    public static void Populate(ComboBox box, ModrinthContentKind? kind)
    {
        string[] categories = kind switch
        {
            ModrinthContentKind.ResourcePack => ["realistic", "simplistic", "vanilla-like", "gui", "audio", "blocks",
                "items", "models", "environment", "fonts", "decoration", "equipment", "combat", "utility"],
            null => ["adventure", "challenging", "combat", "lightweight", "magic", "multiplayer", "optimization",
                "quests", "technology"],
            _ => ["adventure", "decoration", "equipment", "food", "game-mechanics", "library", "magic", "mobs",
                "optimization", "storage", "technology", "transportation", "utility", "worldgen"]
        };
        var selected = box.SelectedValue as string;
        box.Items.Clear();
        box.SelectedValuePath = "Tag";
        box.Items.Add(new ComboBoxItem { Tag = "", Content = HakoStrings.Get("CatalogCategoryAll") });
        foreach (var category in categories)
            box.Items.Add(new ComboBoxItem { Tag = category, Content = HakoStrings.Get("CatalogCategory" + category) });
        box.SelectedValue = selected ?? "";
        if (box.SelectedIndex < 0) box.SelectedIndex = 0;
    }
}
