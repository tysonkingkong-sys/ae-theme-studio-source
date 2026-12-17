using System;
using System.IO;
using System.Runtime.CompilerServices;
using AeThemeStudio.Core;

namespace AeThemeStudio.Tests;

/// <summary>
/// Runs before any test: the app's data folder becomes a scratch folder and After Effects is out of reach. The
/// tests open real windows of the app in-process; without this they wrote into the real %APPDATA%\AeThemeStudio
/// and sent scripts to whatever After Effects was open on the machine.
/// </summary>
static class TestSetup
{
    [ModuleInitializer]
    internal static void Init()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "aets-testdata-" + Environment.ProcessId);
        Directory.CreateDirectory(scratch);
        Environment.SetEnvironmentVariable("AETHEMESTUDIO_DATA", scratch);
        InterfaceTintService.Offline = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            // Scratch folders the tests made and didn't remove themselves ("aets-..." in TEMP), this run's and older ones.
            try
            {
                foreach (var left in Directory.GetDirectories(Path.GetTempPath(), "aets-*"))
                {
                    try { Directory.Delete(left, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}

/// <summary>
/// One UI thread for every test that opens the app's windows. WPF allows a single Application per process, and its
/// resources belong to the thread that made it, so window tests each starting their own thread trip over each other.
/// </summary>
static class TestUi
{
    static readonly object Gate = new();
    static readonly object OneAtATime = new();
    static System.Windows.Threading.Dispatcher? _dispatcher;

    static System.Windows.Threading.Dispatcher Dispatcher()
    {
        lock (Gate)
        {
            if (_dispatcher != null) return _dispatcher;
            var ready = new System.Threading.ManualResetEventSlim();
            var thread = new System.Threading.Thread(() =>
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/AeThemeStudio;component/Themes/Styles.xaml", UriKind.Absolute),
                });
                _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.Set();
                System.Windows.Threading.Dispatcher.Run();
            }) { IsBackground = true, Name = "test UI" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            ready.Wait();
            return _dispatcher!;
        }
    }

    /// <summary>Runs a window test on the UI thread; false if it didn't finish in time (a question left open).</summary>
    public static bool Run(Action test, TimeSpan? patience = null)
    {
        // One window test at a time: a test that pumps the message loop would otherwise start running the next
        // test's queued work in the middle of its own.
        lock (OneAtATime)
        {
            Exception? failure = null;
            var done = new System.Threading.ManualResetEventSlim();
            Dispatcher().BeginInvoke(() =>
            {
                try { test(); }
                catch (Exception ex) { failure = ex; }
                finally { done.Set(); }
            });
            if (!done.Wait(patience ?? TimeSpan.FromMinutes(5))) return false;
            if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
            return true;
        }
    }
}
