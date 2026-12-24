using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // Whoever opens xa sk5 while a newer release exists is asked; nothing is downloaded and nobody is asked twice in a row.
    private static async Task RunUpdateQuestion()
    {
        string output = Path.Combine(Root, "artifacts", "update-question"); Directory.CreateDirectory(output);
        string state = Path.Combine(Path.GetTempPath(), "xa-update-question-" + Guid.NewGuid().ToString("N") + ".json");
        var fixture = new Fixture(); fixture.Discovery.TrySetResult([]); fixture.Adapters.TrySetResult([]);
        var main = new MainWindow(new FakeBackend(fixture), backgroundNotification: (_, _, _) => { }) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        ((System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", Private)!.GetValue(main)!).Visible = false;
        void Set(string field, object? value) => typeof(MainWindow).GetField(field, Private)!.SetValue(main, value);
        AppRelease Release(string version) => new(1, version, DateTimeOffset.UtcNow.AddHours(-1), "修正項目一。\n修正項目二。", new("x.zip", 1, new string('A', 64)));
        AppRelease? available = Release("99.0.1"); var looks = new List<TimeSpan[]>();
        Func<TimeSpan[], CancellationToken, Task<AppRelease?>> find = (delays, _) => { looks.Add(delays); return Task.FromResult<AppRelease?>(available); };
        Set("findRelease", find); Set("updateReminderFile", state);
        Window? Question() => main.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.IsVisible && w.Title == "xa sk5 有新版本");
        IEnumerable<T> All<T>(DependencyObject o) where T : DependencyObject { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) { var c = VisualTreeHelper.GetChild(o, i); if (c is T t) yield return t; foreach (var d in All<T>(c)) yield return d; } }
        async Task Answer(string text) { All<Button>(Question()!).Single(b => (string)b.Content == text).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); await Until(() => Question() is null); await Settle(); }
        // An unseen desktop has no foreground window: say what Windows says when the user clicks the window.
        void Click() => typeof(Window).GetMethod("OnActivated", Private)!.Invoke(main, [EventArgs.Empty]);
        async Task Settle() { for (int i = 0; i < 5; i++) { await Task.Delay(30); await Dispatcher.Yield(DispatcherPriority.Background); } }
        async Task Reopen(TimeSpan sinceLook, TimeSpan sinceQuestion)
        {
            Set("lastUpdateLook", DateTimeOffset.UtcNow - sinceLook); Set("lastUpdateQuestion", DateTimeOffset.UtcNow - sinceQuestion);
            main.Hide(); await Settle(); main.Show(); await Settle(); Click(); await Settle();
        }
        try {
            main.Show(); await Until(() => looks.Count == 1); await Settle(); Click(); await Until(() => Question() is not null);
            Check(looks[0].SequenceEqual(UpdateReminder.OpenedDelays), "A start by hand waits as long as a start with Windows.");
            Check(All<TextBlock>(Question()!).Any(t => t.Text == "有新版本 99.0.1，要現在更新嗎？") && All<TextBox>(Question()!).Single().Text.Contains("修正項目二"), "The question names neither the version nor its changes.");
            SaveBulkImage(Question()!, Path.Combine(output, "update-question.png"));
            await Answer("下次再說");

            var hour = TimeSpan.FromHours(1); await Reopen(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2)); Check(looks.Count == 1 && Question() is null, "Every opening goes online.");
            await Reopen(hour, hour); Check(looks.Count == 2 && Question() is null, "The same version is asked about again after an hour.");
            available = Release("99.0.2"); await Reopen(hour, hour); Check(Question() is not null, "A newer version than the refused one is not mentioned."); await Answer("下次再說");
            await Reopen(5 * hour, 5 * hour); Check(Question() is not null, "A window opened from the tray hours later does not ask."); await Answer("略過這個版本");
            await Reopen(5 * hour, 5 * hour); Check(Question() is null && UpdateReminder.Read(state).SkippedVersion == "99.0.2", "A skipped version is asked about again.");
            available = Release("0.0.1"); await Reopen(5 * hour, 5 * hour); Check(Question() is null, "An older release is offered.");
            available = null; int before = looks.Count; await Reopen(5 * hour, 5 * hour); Check(Question() is null && looks.Count == before + 1, "An unreachable source shows a question.");
            Console.WriteLine("Update question WPF verification passed: " + output);
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); Question()?.Close(); main.Close(); if (File.Exists(state)) File.Delete(state); }
    }
}
