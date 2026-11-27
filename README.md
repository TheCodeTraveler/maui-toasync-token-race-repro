# maui-toasync-token-race-repro

`FadeToAsync`, `TranslateToAsync` and the other `*ToAsync` extensions abort by animation name when their `CancellationToken` is cancelled. If the token is cancelled off the UI thread, the abort is only queued. A newer animation with the same name that starts before the queue drains is aborted by the old token: it reports cancelled and stays at its start value.

## Run locally

```
./run-legs.sh      # needs the .NET SDK from global.json (11.0.100); no workload, no device
```

## Observed vs expected

- Observed: `second` (no token) completes at once with `true` (cancelled) without rendering a frame. Opacity stays at about 0.95 (target 1), `TranslationX` at about 5 (target 200).
- Expected: `second` runs its full length, returns `false` and reaches its target. The token belongs to `first`, which already ended.

Trigger, on the UI thread: start `first` with a token, cancel the token from another thread (for example `CancellationTokenSource(TimeSpan)` or `CancelAfter`), then start `second` with the same name. The UI thread is idle only after `second` has started, so the queued abort lands on `second`.

## Versions

- Microsoft.Maui.Controls 11.0.10, .NET SDK 11.0.100, net11.0, ubuntu-24.04.
- The code is identical in `main`. The token overloads arrived in 11.0 with dotnet/maui#33372.
- Actions are pinned by commit SHA: checkout v7.0.1, setup-dotnet v6.1.0, upload-artifact v7.

## Legs

| Leg | What | Expected |
|---|---|---|
| bug-fade, bug-translate | cancel `first`'s token off the UI thread, start `second`, let the UI thread go idle | `second` aborted at once, value short of target |
| control-ui-fade, control-ui-translate | same, but cancel on the UI thread (abort runs inline) | `second` reaches its target |
| control-no-token | `first` has no token | `second` reaches its target |
| fix-fade, fix-translate | same as bug, with the fix applied at the call site | `second` reaches its target |

- The tests run MAUI's real `AnimationManager` and `*ToAsync` code. Only the platform pieces are replaced: a manual ticker (frames fire when the test says), a handler stub that supplies the `AnimationManager`, and a dispatcher whose queue drains when the test thread goes idle. The test thread plays the UI thread, and a dedicated thread cancels the token.
- Each leg fails unless its test passed and its marker line is in `results/markers.txt`. The workflow is green only when all 7 legs are OK, so it needs the bug shown and the controls and fixes clean.
- The fix leg applies the recommended guard from user code: it passes no token to MAUI and aborts only while its own run is incomplete. The library fix itself is internal.

CI: (run link added after the first run)

Upstream issue: (to be filed). Related: dotnet/maui#40535 (same animation code), dotnet/maui#29628 (an abort loop in the same code).

## Root cause and recommended fix

- `src/Controls/src/Core/ViewExtensions.cs` (`AnimateToAsyncCore`, `TranslateToAsync`) registers `cancellationToken.Register(() => v.Dispatcher.DispatchIfRequired(() => v.AbortAnimation(name)))`. The abort is by name, not by run. On the UI thread it runs inline and is safe, because the registration is disposed in `Finished`. Off the UI thread it is queued, and it aborts whatever holds the name when it runs.
- Fix: abort only while this run is live, for example `() => { if (!tcs.Task.IsCompleted) v.AbortAnimation(name); }`, at the four registration sites. Everything is sequenced on the UI thread, so a completed task means the run no longer owns the name.
