# maui-toasync-token-race-repro

`FadeToAsync`, `TranslateToAsync` and the other `*ToAsync` extensions abort by animation name when their `CancellationToken` is cancelled. If the token is cancelled off the UI thread, the abort is only queued. A newer animation with the same name that starts before the queue drains is aborted by the old token: it reports cancelled and stays at its start value.

## Run locally

```
./run-legs.sh      # needs the .NET SDK from global.json (11.0.100); no workload, no device
```

## Observed vs expected

- Observed: `second` (no token) completes at once with `true` (cancelled) without rendering a frame. Opacity stays at about 0.95 (target 1), `TranslationX` at about 5 (target 200). On the Android emulator: opacity 0.548 after 5 ms, `TranslationX` 9.6 after 4 ms.
- Expected: `second` runs its full length, returns `false` and reaches its target. The token belongs to `first`, which already ended.

Trigger, on the UI thread: start `first` with a token, cancel the token from another thread (for example `CancellationTokenSource(TimeSpan)` or `CancelAfter`), then start `second` with the same name. The UI thread is idle only after `second` has started, so the queued abort lands on `second`.

## Versions and platforms

- Microsoft.Maui.Controls 11.0.10, .NET SDK 11.0.100, net11.0 (managed legs on ubuntu-24.04) and net11.0-android (app on an API 36 x86_64 emulator, animations on, Release).
- The code is identical in `main` (4ea2adc5). The token overloads arrived in 11.0 with dotnet/maui#33372.
- Platforms: Android is proven on an emulator by the `android` job. iOS, Mac Catalyst and Windows are from source: the code is shared Controls code and their dispatchers also post.
- Real-world trigger: a `CancelAfter` timer fires while the UI thread is handling a tap that starts a new `FadeToAsync`. The new fade is cancelled at once and the view stays faded.

## Legs

| Leg | What | Expected |
|---|---|---|
| bug-fade, bug-translate | cancel `first`'s token off the UI thread, start `second`, let the UI thread go idle | `second` aborted at once, value short of target |
| control-ui-fade, control-ui-translate | same, but cancel on the UI thread (abort runs inline) | `second` reaches its target |
| control-no-token | `first` has no token | `second` reaches its target |
| fix-fade, fix-translate | same as bug, with the fix applied at the call site | `second` reaches its target |
| control-live-fade | cancel off the UI thread, no `second`, MAUI as shipped, then the UI thread goes idle | `first` ends on that pump (reports cancelled), value strictly between start and target |
| fix-live-fade, fix-live-translate | same, with the fix at the call site | same: the guard really aborts `first`, so a fix that never aborts fails these legs |
| android job, 6 cells | the same bug, control and fix cells on a real dispatcher: `first = FadeToAsync(0, 2000)`, cancel after 150 ms, then `second = FadeToAsync(1, 300)`; the same with `TranslateToAsync` | bug cells: `secondCancelled=True`, final short of target, under 150 ms. Control and fix cells: `False`, final at target, at least 250 ms |

- The tests run MAUI's real `AnimationManager` and `*ToAsync` code. Only the platform pieces are replaced: a manual ticker (frames fire when the test says), a handler stub that supplies the `AnimationManager`, and a dispatcher whose queue drains when the test thread goes idle. The test thread plays the UI thread, and a dedicated thread cancels the token.
- Each leg fails unless its test passed and its marker line is in `results/markers.txt`. The `token-race` job needs all 10 legs OK. The `android` job needs STARTED, DONE and all 6 `REPRO_RESULT` lines to match. The `verdict` job (the workflow's overall result) is green only when both jobs are, so it needs the bug shown and the controls and fixes clean on both.
- The fix leg applies the recommended guard from user code: it passes no token to MAUI and aborts only while its own run is incomplete. The library fix itself is internal.

CI: https://github.com/TheCodeTraveler/maui-toasync-token-race-repro/actions/runs/45940702961 (green = every bug leg shows the bug and every control and fix leg is clean)

Upstream issue: https://github.com/dotnet/maui/issues/40688. Related: dotnet/maui#40535 (same animation code), dotnet/maui#29628 (an abort loop in the same code).

## Root cause and recommended fix

- `src/Controls/src/Core/ViewExtensions.cs` (`AnimateToAsyncCore`, `TranslateToAsync`; permalinks at 11.0.10 [`5e4acac2`](https://github.com/dotnet/maui/blob/5e4acac29f253a7e969c2bf0f6479eb110783be2/src/Controls/src/Core/ViewExtensions.cs): [L71-L79](https://github.com/dotnet/maui/blob/5e4acac29f253a7e969c2bf0f6479eb110783be2/src/Controls/src/Core/ViewExtensions.cs#L71-L79), [L87-L91](https://github.com/dotnet/maui/blob/5e4acac29f253a7e969c2bf0f6479eb110783be2/src/Controls/src/Core/ViewExtensions.cs#L87-L91), [L472-L480](https://github.com/dotnet/maui/blob/5e4acac29f253a7e969c2bf0f6479eb110783be2/src/Controls/src/Core/ViewExtensions.cs#L472-L480), [L492-L496](https://github.com/dotnet/maui/blob/5e4acac29f253a7e969c2bf0f6479eb110783be2/src/Controls/src/Core/ViewExtensions.cs#L492-L496); identical on main 4ea2adc5) registers `cancellationToken.Register(() => v.Dispatcher.DispatchIfRequired(() => v.AbortAnimation(name)))`. The abort is by name, not by run. On the UI thread it runs inline and is safe, because the registration is disposed in `Finished`. Off the UI thread it is queued, and it aborts whatever holds the name when it runs.
- Fix: abort only while this run is live, for example `() => { if (!tcs.Task.IsCompleted) v.AbortAnimation(name); }`, at the four abort sites. Everything is sequenced on the UI thread, so a completed task means the run no longer owns the name.
