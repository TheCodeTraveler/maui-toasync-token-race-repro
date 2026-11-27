using System.Globalization;
using Android.Util;

namespace C33Repro;

// Every log line carries the "C33" tag; ci/run-cells.sh and ci/assert-cells.sh filter on it.
public class ProbePage : ContentPage
{
	const string Tag = "C33";
	const uint FirstLength = 2000;
	const uint SecondLength = 300;

	enum Kind { Fade, Translate }

	enum Cancel { OffUiThread, OnUiThread }

	readonly BoxView box = new() { WidthRequest = 100, HeightRequest = 100, Color = Colors.Red };

	public ProbePage()
	{
		Content = new VerticalStackLayout { Children = { box } };
		Loaded += async (_, _) => await RunAllCellsAsync();
	}

	async Task RunAllCellsAsync()
	{
		Log.Info(Tag, "C33 STARTED");

		foreach (var kind in new[] { Kind.Fade, Kind.Translate })
		{
			var name = kind.ToString().ToLowerInvariant();
			await RunCellAsync($"bug-{name}", kind, Cancel.OffUiThread, ownRunAbort: false);
			await RunCellAsync($"control-{name}", kind, Cancel.OnUiThread, ownRunAbort: false);
			await RunCellAsync($"fix-{name}", kind, Cancel.OffUiThread, ownRunAbort: true);
		}

		Log.Info(Tag, "C33 DONE");
	}

	async Task RunCellAsync(string cell, Kind kind, Cancel cancel, bool ownRunAbort)
	{
		try
		{
			box.AbortAnimation(AnimationName(kind));
			box.Opacity = 1;
			box.TranslationX = 0;

			using var cts = new CancellationTokenSource();
			var firstTarget = kind == Kind.Fade ? 0d : 100d;
			var secondTarget = kind == Kind.Fade ? 1d : 200d;

			var first = ownRunAbort
				? StartWithOwnRunAbort(kind, firstTarget, FirstLength, cts.Token)
				: Start(kind, firstTarget, FirstLength, cts.Token);

			await Task.Delay(150);

			if (cancel == Cancel.OffUiThread)
			{
				// Join keeps the UI thread busy, so the abort that MAUI posts cannot run before second starts.
				var thread = new Thread(() => cts.Cancel());
				thread.Start();
				thread.Join();
			}
			else
			{
				cts.Cancel();
			}

			var stopwatch = System.Diagnostics.Stopwatch.StartNew();
			var second = Start(kind, secondTarget, SecondLength, CancellationToken.None);
			var secondCancelled = await second;
			stopwatch.Stop();
			await first;

			var final = kind == Kind.Fade ? box.Opacity : box.TranslationX;
			Log.Info(Tag, string.Create(CultureInfo.InvariantCulture, $"REPRO_RESULT cell={cell} secondCancelled={secondCancelled} elapsedMs={stopwatch.ElapsedMilliseconds} final={final:0.###} target={secondTarget:0.###}"));
		}
		catch (Exception ex)
		{
			Log.Error(Tag, $"C33 CELLERROR cell={cell} {ex}");
		}
	}

	static string AnimationName(Kind kind) => kind == Kind.Fade ? "FadeToAsync" : "TranslateToAsync";

	Task<bool> Start(Kind kind, double target, uint length, CancellationToken token) =>
		kind == Kind.Fade
			? box.FadeToAsync(target, length, Easing.Linear, token)
			: box.TranslateToAsync(target, 0, length, Easing.Linear, token);

	// The fix applied from user code: no token goes to MAUI, and the abort runs only while this run still owns the name.
	Task<bool> StartWithOwnRunAbort(Kind kind, double target, uint length, CancellationToken token)
	{
		var run = Start(kind, target, length, CancellationToken.None);
		token.Register(() =>
		{
			void AbortWhileOwned()
			{
				if (!run.IsCompleted)
					box.AbortAnimation(AnimationName(kind));
			}

			if (box.Dispatcher.IsDispatchRequired)
				box.Dispatcher.Dispatch(AbortWhileOwned);
			else
				AbortWhileOwned();
		});
		return run;
	}
}
