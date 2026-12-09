using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Ginga;

internal sealed record WorkspacePane(string? Profile, string? Directory, bool Vertical = false, double Ratio = .5,
    WorkspacePane? First = null, WorkspacePane? Second = null, bool Focused = false);
internal sealed record WorkspaceTab(string Name, WorkspacePane Layout);
internal sealed record WorkspaceLayout(string Name, WorkspaceTab[] Tabs, int Selected);

internal sealed partial class TerminalWindow
{
    private static string WorkspacePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ginga", "workspaces.json");

    private async Task<WorkspaceLayout> CaptureWorkspaceAsync(string name)
    {
        if (active is null)
            throw new InvalidOperationException("Open a terminal before saving a workspace.");

        var selected = active;
        var pending = new Dictionary<WorkspacePane, TerminalPane>(ReferenceEqualityComparer.Instance);
        var snapshots = tabs.Select(tab =>
        {
            var panes = tab.Frames.ToDictionary(pair => (Control)pair.Value, pair => pair.Key);
            if (tab.ZoomParent?.Children.OfType<PanelZoomPlaceholder>().Single() is { } placeholder)
                panes.Add(placeholder, tab.FocusedPane);
            return new WorkspaceTab(tab.Name, Capture(tab.Root, tab.FocusedPane, panes));
        }).ToArray();
        int selectedIndex = tabs.IndexOf(selected);

        // Capture the tree synchronously so a shell exit during folder queries cannot change its shape.
        var folders = tabs.SelectMany(tab => tab.Frames.Keys).ToDictionary(pane => pane, pane => pane.GetWorkingDirectoryAsync());
        await Task.WhenAll(folders.Values);
        return new WorkspaceLayout(name, snapshots.Select(tab => tab with { Layout = Resolve(tab.Layout) }).ToArray(), selectedIndex);

        WorkspacePane Capture(Control control, TerminalPane focused, Dictionary<Control, TerminalPane> panes)
        {
            if (control is SplitGrid split)
                return new(null, null, split.Direction == Orientation.Vertical, split.Ratio,
                    Capture(split.First, focused, panes), Capture(split.Second, focused, panes));

            var pane = panes[control];
            var snapshot = new WorkspacePane(pane.ShellName, null, Focused: pane == focused);
            pending.Add(snapshot, pane);
            return snapshot;
        }

        WorkspacePane Resolve(WorkspacePane pane) => pane.First is null
            ? pane with { Directory = folders[pending[pane]].GetAwaiter().GetResult() }
            : pane with { First = Resolve(pane.First), Second = Resolve(pane.Second!) };
    }

    private void OpenWorkspace(WorkspaceLayout workspace)
    {
        var fallback = profiles.FirstOrDefault(profile => profile.Name == settings.Profile) ?? profiles.FirstOrDefault();
        if (fallback is null)
            return;

        foreach (var saved in workspace.Tabs)
        {
            var entry = saved.Layout;
            while (entry.First is not null)
                entry = entry.First;
            var profile = ResolveProfile(entry);
            string directory = ResolveDirectory(entry);
            var first = MakePane(profile, directory);
            var tab = new SessionTab(new Grid(), first, profile, directory, saved.Name);
            tab.View.Children.Add(Build(saved.Layout));
            UpdatePaneHeaders(tab);
            tab.View.IsVisible = false;
            sessions.Children.Add(tab.View);
            tabs.Add(tab);
            tabNumber++;

            Control Build(WorkspacePane node)
            {
                if (node.First is not null && node.Second is not null)
                {
                    var split = CreateSplit(node.Vertical ? Orientation.Vertical : Orientation.Horizontal, Math.Clamp(node.Ratio, .05, .95));
                    AttachSplit(split, Build(node.First), Build(node.Second));
                    return split;
                }

                var pane = ReferenceEquals(node, entry) ? first : MakePane(ResolveProfile(node), ResolveDirectory(node));
                if (node.Focused)
                    tab.FocusedPane = pane;
                return FramePane(tab, pane);
            }
        }
        if (tabs.Count > 0)
            SelectTab(tabs[Math.Clamp(workspace.Selected, 0, tabs.Count - 1)]);
        else
            AddDefaultTab();

        ShellProfile ResolveProfile(WorkspacePane pane) => profiles.FirstOrDefault(profile => profile.Name == pane.Profile) ?? fallback;
        string ResolveDirectory(WorkspacePane pane) => Directory.Exists(pane.Directory) ? pane.Directory! : DefaultDirectory;
    }

    internal static List<WorkspaceLayout> ReadWorkspaces(string? path = null)
    {
        path ??= WorkspacePath;
        if (!File.Exists(path))
            return [];
        var records = JsonSerializer.Deserialize<List<WorkspaceLayout>>(File.ReadAllText(path)) ?? [];
        if (records.Any(item => item is null || string.IsNullOrWhiteSpace(item.Name) || item.Tabs is not { Length: > 0 }
            || item.Tabs.Any(tab => tab is null || string.IsNullOrWhiteSpace(tab.Name) || !Valid(tab.Layout))))
            throw new JsonException("The saved workspaces file contains an invalid layout.");
        return records;

        static bool Valid(WorkspacePane? pane) => pane is not null && (pane.First is null && pane.Second is null
            ? !string.IsNullOrWhiteSpace(pane.Profile)
            : Valid(pane.First) && Valid(pane.Second) && double.IsFinite(pane.Ratio));
    }

    internal static void WriteWorkspaces(List<WorkspaceLayout> workspaces, string? path = null)
    {
        path ??= WorkspacePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(workspaces, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private async Task ShowWorkspacesAsync()
    {
        var dialog = new Window { Title = "Workspaces", Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var name = new TextBox { PlaceholderText = "Workspace name" };
        var list = new ListBox { MaxHeight = 270 };
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        List<WorkspaceLayout> saved = [];
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        var save = Button("Save current", "Save this window as a workspace", async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text))
            {
                error.Text = "Enter a workspace name.";
                return;
            }
            await ChangeAsync(async () =>
            {
                var layout = await CaptureWorkspaceAsync(name.Text.Trim());
                var updated = ReadWorkspaces();
                int index = updated.FindIndex(item => item.Name == layout.Name);
                if (index < 0)
                    updated.Add(layout);
                else
                    updated[index] = layout;
                return updated;
            });
        });
        var open = Button("Open new window", "Open the selected workspace in a separate window", () =>
        {
            if (list.SelectedIndex < 0)
                return;
            new TerminalWindow(saved[list.SelectedIndex]).Show();
            dialog.Close();
        });
        var rename = Button("Rename", "Rename selected workspace", async () =>
        {
            if (list.SelectedIndex < 0 || string.IsNullOrWhiteSpace(name.Text))
                return;
            string original = saved[list.SelectedIndex].Name;
            string updatedName = name.Text.Trim();
            await ChangeAsync(() =>
            {
                var updated = ReadWorkspaces();
                int index = updated.FindIndex(item => item.Name == original);
                if (index < 0 || updated.Any(item => item.Name == updatedName))
                    throw new InvalidOperationException("Choose a new workspace name.");
                updated[index] = updated[index] with { Name = updatedName };
                return Task.FromResult(updated);
            });
        });
        var remove = Button("Delete", "Delete the selected saved layout", async () =>
        {
            if (list.SelectedIndex < 0)
                return;
            string selected = saved[list.SelectedIndex].Name;
            await ChangeAsync(() =>
            {
                var updated = ReadWorkspaces();
                updated.RemoveAll(item => item.Name == selected);
                return Task.FromResult(updated);
            });
        });
        foreach (var button in new[] { save, open, rename, remove })
            buttons.Children.Add(button);
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(14), Spacing = 8, Children = { name, list, buttons, error } };

        try { Refresh(ReadWorkspaces()); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
        {
            error.Text = failure.Message;
        }
        await dialog.ShowDialog(this);

        void Refresh(List<WorkspaceLayout> layouts)
        {
            saved = layouts;
            list.ItemsSource = layouts.Select(item => item.Name).ToArray();
        }

        async Task ChangeAsync(Func<Task<List<WorkspaceLayout>>> edit)
        {
            buttons.IsEnabled = false;
            try
            {
                var updated = await edit();
                WriteWorkspaces(updated);
                Refresh(updated);
                error.Text = "";
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                error.Text = failure.Message;
            }
            finally { buttons.IsEnabled = true; }
        }
    }
}
