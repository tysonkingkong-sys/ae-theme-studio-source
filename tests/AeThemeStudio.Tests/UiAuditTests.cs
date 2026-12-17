using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AeThemeStudio.Core;
using AeThemeStudio.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace AeThemeStudio.Tests;

public class UiAuditTests
{
    readonly ITestOutputHelper _out;
    public UiAuditTests(ITestOutputHelper output) => _out = output;

    sealed class BindingCatcher : TraceListener
    {
        public List<string> Messages { get; } = new();
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) Messages.Add(message); }
        public override void WriteLine(string? message) { if (!string.IsNullOrWhiteSpace(message)) Messages.Add(message); }
    }

    static void OnSta(Action test) => Assert.True(TestUi.Run(test), "the window test never finished");

    static void Pump(int ms = 120)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    static void EnsureAppResources()
    {
        // The shared test UI thread (TestUi) made the Application and its resources.
    }

    [Fact]
    public void WalkAllWindowsAndTabsForBindingErrorsAndDirtyState() => OnSta(() =>
    {
        EnsureAppResources();
        var catcher = new BindingCatcher();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        PresentationTraceSources.DataBindingSource.Listeners.Add(catcher);
        try
        {
            var win = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            win.Show();
            Pump(400);

            // Switch to Studio and walk every tab.
            var showStudio = typeof(MainWindow).GetMethod("ShowStudio", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            showStudio.Invoke(win, new object[] { false });
            Pump(200);

            var tabs = (TabControl)win.FindName("Tabs")!;
            var editedBadge = (FrameworkElement)win.FindName("EditedBadge")!;
            var dirtyTabs = new List<string>();
            for (var i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                Pump(120);
                var header = (string)((TabItem)tabs.Items[i]).Header;
                if (editedBadge.Visibility == Visibility.Visible) dirtyTabs.Add(header);
            }

            // Also instantiate WallpaperWindow and LayoutEditorWindow offscreen.
            var wp = new WallpaperWindow(new WallpaperSettings(), () => { })
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            wp.Show();
            Pump(150);
            wp.Close();

            var editorField = (EditorState)typeof(MainWindow).GetField("_editor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(win)!;
            var changeBgBefore = editorField.ChangeBackgrounds;
            var le = new LayoutEditorWindow(editorField, null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            le.Show();
            Pump(250);
            le.Close();
            Assert.Equal(changeBgBefore, editorField.ChangeBackgrounds);

            // Cleanly close MainWindow without triggering Application.Shutdown
            typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(win, true);
            win.Close();
            Pump(100);

            foreach (var m in catcher.Messages.Distinct()) _out.WriteLine("BINDING: " + m);
            foreach (var dt in dirtyTabs) _out.WriteLine("UNEXPECTED DIRTY ON TAB: " + dt);

            Assert.Empty(dirtyTabs);
            Assert.Empty(catcher.Messages);
        }
        finally
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(catcher);
        }
    });

    [Fact]
    public void PanelBackgroundRoleIsPreservedInConfigAndThumbCaptions()
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aets-role-" + Guid.NewGuid().ToString("N") + ".jpg");
        System.IO.File.WriteAllBytes(temp, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        try
        {
            var layer = new ImageLayer
            {
                Path = temp,
                Target = ImageLayer.OnePanel,
                Panel = "Timeline",
                Role = PanelFills.BackgroundRole,
                Opacity = 0.95,
            };
            var config = InterfaceTintService.BuildConfig(null, null, new PanelBackgrounds { Layers = new() { layer } }, "AeInterfaceTint-0123456789.dll", l => l.Path);
            Assert.Contains($"|{PanelFills.BackgroundRole}", config);

            var thumbs = AssetThumb.For(new[] { layer }, null);
            Assert.Single(thumbs);
            Assert.Equal("Timeline art", thumbs[0].Caption);
        }
        finally
        {
            if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp);
        }
    }

    [Fact]
    public void SearchNarrowsTheLibraryWithoutDroppingEditsAndEscGoesBack() => OnSta(() =>
    {
        var win = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        win.Show();
        Pump(300);
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var list = (ListBox)win.FindName("ThemeList")!;
            var search = (TextBox)win.FindName("SearchBox")!;
            var editor = (EditorState)typeof(MainWindow).GetField("_editor", flags)!.GetValue(win)!;
            var all = list.Items.Count;
            var open = list.SelectedItem;
            Assert.True(all > 0 && open != null);
            editor.Name = "edited, not saved";

            search.Text = "no theme is called this";
            Pump(60);
            Assert.Empty(list.Items);
            search.Text = "";
            Pump(60);
            Assert.Equal(all, list.Items.Count);
            Assert.Same(open, list.SelectedItem);            // its card is lit again
            Assert.Equal("edited, not saved", editor.Name);  // and the edit is still there

            typeof(MainWindow).GetMethod("ShowStudio", flags)!.Invoke(win, new object[] { false });
            var studio = (FrameworkElement)win.FindName("StudioView")!;
            Assert.Equal(Visibility.Visible, studio.Visibility);
            win.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, System.Windows.Input.Key.Escape)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            Assert.Equal(Visibility.Collapsed, studio.Visibility);
        }
        finally
        {
            typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(win, true);
            win.Close();
        }
    });

    [Fact]
    public void QuickStartMakesAThemeThatChangesOneThing() => OnSta(() =>
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var win = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        // No first-run tour: it starts a moment after the window shows and walks back to the Library.
        ((AppSettings)typeof(MainWindow).GetField("_settings", flags)!.GetValue(win)!).TourSeen = true;
        win.Show();
        Pump(300);
        try
        {
            var editor = (EditorState)typeof(MainWindow).GetField("_editor", flags)!.GetValue(win)!;
            Theme Start(string kind)
            {
                typeof(MainWindow).GetMethod("QuickStart_Click", flags)!.Invoke(win, new object[] { new MenuItem { Tag = kind }, new RoutedEventArgs() });
                Pump(200);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)win.FindName("StudioView")!).Visibility);
                Assert.Equal("Colors", ((TabItem)((TabControl)win.FindName("Tabs")!).SelectedItem).Header);
                typeof(MainWindow).GetMethod("ShowLibrary", flags)!.Invoke(win, new object[] { false }); // where the button is
                Assert.False((bool)typeof(MainWindow).GetProperty("IsDirty", flags)!.GetValue(win)!); // saved in My themes, nothing to lose
                return editor.ToTheme();
            }

            var highlight = Start("highlight");
            Assert.Equal("#FF4FA3", highlight.Interface!.Palette!.Accent);
            Assert.Equal("#323232", highlight.Interface.Palette.Panel); // After Effects' own grey
            Assert.Null(highlight.Brightness);
            Assert.Null(highlight.Fonts);
            // After Effects' own greys must not be called hard to read.
            Assert.NotEqual(Visibility.Visible, ((FrameworkElement)win.FindName("ReadabilityRow")!).Visibility);

            var light = Start("light");
            Assert.Equal(1, light.Brightness);
            Assert.Equal(0, light.Interface!.Strength);
            Assert.Null(light.Fonts);

            var text = Start("text");
            Assert.Equal(1.15, text.Fonts!.Scale);
            Assert.Null(text.Interface);
            Assert.Null(text.Brightness);
        }
        finally
        {
            typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(win, true);
            win.Close();
        }
    });

    [Fact]
    public void SomethingGoingWrongIsKeptForTheReportAndOffersToCopyIt() => OnSta(() =>
    {
        var win = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ShowActivated = false, ShowInTaskbar = false };
        win.Show();
        Pump(300);
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            void Status(string text, bool error) => typeof(MainWindow).GetMethod("SetStatus", flags)!.Invoke(win, new object[] { text, error, false });
            var button = (Button)win.FindName("CopyReportButton")!;
            var kept = System.IO.Path.Combine(AppPaths.DataDir, "problems.txt");
            if (System.IO.File.Exists(kept)) System.IO.File.Delete(kept);

            Status("All fine.", false);
            Assert.NotEqual(Visibility.Visible, button.Visibility);
            Assert.False(System.IO.File.Exists(kept));

            for (var i = 1; i <= 45; i++) Status($"Problem {i}", true);
            Assert.Equal(Visibility.Visible, button.Visibility);
            var lines = System.IO.File.ReadAllLines(kept);
            Assert.Equal(40, lines.Length); // the newest forty, each with when it happened
            Assert.EndsWith("  Problem 6", lines[0]);
            Assert.EndsWith("  Problem 45", lines[^1]);
            Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d  ", lines[^1]);

            Status("All fine again.", false);
            Assert.NotEqual(Visibility.Visible, button.Visibility);
        }
        finally
        {
            typeof(MainWindow).GetField("_exiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(win, true);
            win.Close();
        }
    });

    [Fact]
    public void ThemeEntryDetailDoesNotReportSplashForLoopOnlyTheme()
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aets-loop-" + Guid.NewGuid().ToString("N") + ".mp4");
        System.IO.File.WriteAllBytes(temp, new byte[] { 0, 0, 0, 0 });
        try
        {
            var theme = new Theme
            {
                Name = "Loop Only",
                Backgrounds = new PanelBackgrounds
                {
                    Layers = new() { new ImageLayer { Path = temp, Target = ImageLayer.Window } },
                },
                Splash = null,
            };
            var entry = new ThemeEntry(theme, ThemeKind.User);
            Assert.Equal("1 loop", entry.Detail);
        }
        finally
        {
            if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp);
        }
    }
}
