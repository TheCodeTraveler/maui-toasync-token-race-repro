using System.Globalization;
using Microsoft.Maui;
using Microsoft.Maui.Animations;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TokenRace.Tests;

public class TokenRaceTests
{
	enum Animation { Fade, Translate }

	enum Cancel { OffUiThread, OnUiThread, NoToken }

	// Models the platform ticker: frames arrive only when the test fires them.
	sealed class ManualTicker : ITicker
	{
		public bool IsRunning { get; private set; }
		public bool SystemEnabled => true;
		public int MaxFps { get; set; } = 60;
		public Action Fire { get; set; }
		public void Start() => IsRunning = true;
		public void Stop() => IsRunning = false;
	}

	// The thread that creates it plays the UI thread. Posted work runs only when that thread calls Pump, like a message loop that is busy until it returns to idle.
	sealed class QueuedUiDispatcher : IDispatcher, IDispatcherProvider
	{
		readonly Thread uiThread = Thread.CurrentThread;
		readonly Queue<Action> queue = new();

		public bool IsDispatchRequired => Thread.CurrentThread != uiThread;

		public int PendingCount { get { lock (queue) { return queue.Count; } } }

		public bool Dispatch(Action action)
		{
			lock (queue) { queue.Enqueue(action); }
			return true;
		}

		public bool DispatchDelayed(TimeSpan delay, Action action) => throw new NotSupportedException();

		public IDispatcherTimer CreateTimer() => throw new NotSupportedException();

		public IDispatcher GetForCurrentThread() => this;

		public void Pump()
		{
			while (true)
			{
				Action next;
				lock (queue)
				{
					if (queue.Count == 0)
						return;
					next = queue.Dequeue();
				}
				next();
			}
		}
	}

	sealed class Services(IAnimationManager animationManager) : IServiceProvider
	{
		public object GetService(Type serviceType) => serviceType == typeof(IAnimationManager) ? animationManager : null;
	}

	sealed class Context(IServiceProvider services) : IMauiContext
	{
		public IServiceProvider Services { get; } = services;
		public IMauiHandlersFactory Handlers => throw new NotSupportedException();
	}

	// Gives the view an IMauiContext, which is how MAUI finds the AnimationManager for a view.
	sealed class Handler(IMauiContext mauiContext) : IViewHandler
	{
		public object PlatformView => null;
		public IView VirtualView { get; private set; }
		IElement IElementHandler.VirtualView => VirtualView;
		public bool HasContainer { get; set; }
		public object ContainerView => null;
		public Microsoft.Maui.Graphics.Size GetDesiredSize(double widthConstraint, double heightConstraint) => default;
		public void PlatformArrange(Microsoft.Maui.Graphics.Rect frame) { }
		public IMauiContext MauiContext { get; } = mauiContext;
		public void SetMauiContext(IMauiContext mauiContext) { }
		public void SetVirtualView(IElement view) => VirtualView = (IView)view;
		public void UpdateValue(string property) { }
		public void Invoke(string command, object args = null) { }
		public void DisconnectHandler() { }
	}

	sealed record Outcome(bool SecondReportedCancelled, bool SecondCompletedBeforeFirstFrame, double FinalValue, double Target, bool FirstReportedCancelled);

	static Task<bool> StartAnimation(VisualElement view, Animation animation, double target, uint length, CancellationToken token) =>
		animation == Animation.Fade
			? view.FadeToAsync(target, length, Easing.Linear, token)
			: view.TranslateToAsync(target, 0, length, Easing.Linear, token);

	static double ReadValue(VisualElement view, Animation animation) =>
		animation == Animation.Fade ? view.Opacity : view.TranslationX;

	// The fix applied from user code: no token goes to MAUI, and the abort runs only while this run still owns the name.
	static Task<bool> StartAnimationWithOwnRunAbort(VisualElement view, Animation animation, double target, uint length, CancellationToken token)
	{
		var run = StartAnimation(view, animation, target, length, CancellationToken.None);
		var name = animation == Animation.Fade ? "FadeToAsync" : "TranslateToAsync";
		token.Register(() =>
		{
			void AbortWhileOwned()
			{
				if (!run.IsCompleted)
					view.AbortAnimation(name);
			}

			if (view.Dispatcher.IsDispatchRequired)
				view.Dispatcher.Dispatch(AbortWhileOwned);
			else
				AbortWhileOwned();
		});
		return run;
	}

	// A dedicated thread: Task.Run(...).Wait() may inline the work on the calling thread, which would make the cancel run on the UI thread.
	static void CancelOnAnotherThread(CancellationTokenSource cts)
	{
		var thread = new Thread(() => cts.Cancel());
		thread.Start();
		thread.Join();
	}

	static Outcome Run(Animation animation, Cancel cancel, bool ownRunAbort = false)
	{
		var uiDispatcher = new QueuedUiDispatcher();
		DispatcherProvider.SetCurrent(uiDispatcher);

		var ticker = new ManualTicker();
		using var animationManager = new AnimationManager(ticker);
		var view = new BoxView();
		((Element)view).Handler = new Handler(new Context(new Services(animationManager)));

		var firstTarget = animation == Animation.Fade ? 0d : 100d;
		var secondTarget = animation == Animation.Fade ? 1d : 200d;
		if (animation == Animation.Fade)
			view.Opacity = 1;

		using var cts = new CancellationTokenSource();
		var firstToken = cancel == Cancel.NoToken ? CancellationToken.None : cts.Token;
		var first = ownRunAbort
			? StartAnimationWithOwnRunAbort(view, animation, firstTarget, 2000, firstToken)
			: StartAnimation(view, animation, firstTarget, 2000, firstToken);

		// One frame about 100 ms in, so first holds a mid value that is neither the start nor the end.
		Thread.Sleep(100);
		ticker.Fire();

		switch (cancel)
		{
			case Cancel.OffUiThread:
				// The UI thread is blocked here, so the abort that MAUI posts cannot run yet.
				CancelOnAnotherThread(cts);
				Assert.Equal(1, uiDispatcher.PendingCount);
				break;
			case Cancel.OnUiThread:
				cts.Cancel();
				break;
			case Cancel.NoToken:
				break;
		}

		// Same name as first, no token: starting it aborts first inline.
		var second = StartAnimation(view, animation, secondTarget, 300, CancellationToken.None);

		// The UI thread goes idle: the queued abort, if any, runs now.
		uiDispatcher.Pump();
		var secondCompletedBeforeFirstFrame = second.IsCompleted;

		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (!second.IsCompleted && DateTime.UtcNow < deadline)
		{
			Thread.Sleep(16);
			ticker.Fire();
			uiDispatcher.Pump();
		}

		Assert.True(second.IsCompleted, "second never completed");
		Assert.True(first.IsCompleted, "first never completed");
		return new Outcome(second.Result, secondCompletedBeforeFirstFrame, ReadValue(view, animation), secondTarget, first.Result);
	}

	static readonly string ResultsDir = Environment.GetEnvironmentVariable("RESULTS_DIR") ?? "results";

	// A passing test prints nothing, so the CI script asserts on marker lines in a file.
	static void WriteMarker(string line)
	{
		Directory.CreateDirectory(ResultsDir);
		File.AppendAllText(Path.Combine(ResultsDir, "markers.txt"), line + Environment.NewLine);
	}

	static string Describe(Animation animation, Outcome o) =>
		string.Create(CultureInfo.InvariantCulture, $"{animation} secondCancelled={o.SecondReportedCancelled} secondDoneWithoutAFrame={o.SecondCompletedBeforeFirstFrame} finalValue={o.FinalValue:0.###} target={o.Target:0.###}");

	static void AssertBug(Animation animation)
	{
		var o = Run(animation, Cancel.OffUiThread);
		Assert.True(o.FirstReportedCancelled);
		Assert.True(o.SecondReportedCancelled, "second should have been aborted by first's stale cancellation");
		Assert.True(o.SecondCompletedBeforeFirstFrame);
		Assert.True(o.FinalValue < o.Target - 0.001, "second should be stuck before its target");
		WriteMarker($"MARKER BUG {Describe(animation, o)}");
	}

	static void AssertClean(string label, Animation animation, Outcome o)
	{
		Assert.True(o.FirstReportedCancelled);
		Assert.False(o.SecondReportedCancelled);
		Assert.False(o.SecondCompletedBeforeFirstFrame);
		Assert.Equal(o.Target, o.FinalValue, 3);
		WriteMarker($"MARKER {label} {Describe(animation, o)}");
	}

	[Fact] public void Bug_Fade_CancelledOffUiThread() => AssertBug(Animation.Fade);

	[Fact] public void Bug_Translate_CancelledOffUiThread() => AssertBug(Animation.Translate);

	[Fact] public void Control_Fade_CancelledOnUiThread() => AssertClean("CONTROL-UI", Animation.Fade, Run(Animation.Fade, Cancel.OnUiThread));

	[Fact] public void Control_Translate_CancelledOnUiThread() => AssertClean("CONTROL-UI", Animation.Translate, Run(Animation.Translate, Cancel.OnUiThread));

	[Fact] public void Control_Fade_NeverCancelled() => AssertClean("CONTROL-NOTOKEN", Animation.Fade, Run(Animation.Fade, Cancel.NoToken));

	[Fact] public void Fix_Fade_OwnRunAbort() => AssertClean("FIX", Animation.Fade, Run(Animation.Fade, Cancel.OffUiThread, ownRunAbort: true));

	[Fact] public void Fix_Translate_OwnRunAbort() => AssertClean("FIX", Animation.Translate, Run(Animation.Translate, Cancel.OffUiThread, ownRunAbort: true));

	enum Guard { None, OwnRunAbort }

	// No second run: the queued abort is the only thing that can end first, so a guard that never aborts leaves first running.
	static void RunLive(string label, Animation animation, Guard guard)
	{
		var uiDispatcher = new QueuedUiDispatcher();
		DispatcherProvider.SetCurrent(uiDispatcher);

		var ticker = new ManualTicker();
		using var animationManager = new AnimationManager(ticker);
		var view = new BoxView();
		((Element)view).Handler = new Handler(new Context(new Services(animationManager)));

		var start = animation == Animation.Fade ? 1d : 0d;
		var target = animation == Animation.Fade ? 0d : 100d;
		if (animation == Animation.Fade)
			view.Opacity = 1;

		using var cts = new CancellationTokenSource();
		var first = guard == Guard.OwnRunAbort
			? StartAnimationWithOwnRunAbort(view, animation, target, 2000, cts.Token)
			: StartAnimation(view, animation, target, 2000, cts.Token);

		Thread.Sleep(100);
		ticker.Fire();
		Assert.False(first.IsCompleted, "first should still be running before the cancel");

		CancelOnAnotherThread(cts);
		Assert.Equal(1, uiDispatcher.PendingCount);
		Assert.False(first.IsCompleted, "the abort must still be queued");

		uiDispatcher.Pump();

		Assert.True(first.IsCompleted, "first should end on the pump that drains the queued abort, without another frame");
		Assert.True(first.Result, "first should report cancelled");
		var value = ReadValue(view, animation);
		var low = Math.Min(start, target);
		var high = Math.Max(start, target);
		Assert.True(value > low + 0.001 && value < high - 0.001, $"value {value} should stay strictly between {start} and {target}");
		WriteMarker(string.Create(CultureInfo.InvariantCulture, $"MARKER {label} {animation} firstCancelled=True endedOnPump=True value={value:0.###} start={start:0.###} target={target:0.###}"));
	}

	[Fact] public void ControlLive_Fade_QueuedAbortEndsFirst() => RunLive("CONTROL-LIVE", Animation.Fade, Guard.None);

	[Fact] public void FixLive_Fade_OwnRunAbortEndsFirst() => RunLive("FIX-LIVE", Animation.Fade, Guard.OwnRunAbort);

	[Fact] public void FixLive_Translate_OwnRunAbortEndsFirst() => RunLive("FIX-LIVE", Animation.Translate, Guard.OwnRunAbort);
}
