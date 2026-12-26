# GameCore Platform: skill notes

Package `com.gamecore.platform` (namespace `GameCore.Platforms`). Requires the framework. Steam code is in `Adapters/Steam`, compiled only with
Steamworks.NET. Google Play Games is in `Adapters/GooglePlay`, compiled on Android with `GAMECORE_GOOGLE_PLAY` and Google's plugin 2.x. Game Center is in
`Adapters/GameCenter`: logic in `GameCenterPlatform.cs` (testable everywhere), GameKit calls in `Plugins/iOS/GameCoreGameKit.mm`.

- Service: `Core.Get<IPlatformService>()`. Installer: `PlatformModuleInstaller` / `PlatformInstallerBehaviour`.
- Never call Steamworks or PlayGamesPlatform from game code. Calls are safe everywhere; without a store they are local.
- Mobile signs in after the start: `IsSignedIn`, `SignInAsync()` for a button, `PlatformSignedInEvent` to sync the save again.
- Google ids differ from Steam names: map them in `PlatformSettings.GooglePlayIds`, never in game code.
- Call `SyncSaveAsync(key)` before loading a save and after saving it. Reload the save on `Downloaded`. Always pass a conflict callback in the
  shipped game.
- New store: implement `IPlatformProvider` in its own assembly and add a factory to `PlatformService.Providers` from
  `[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)]`, with `[assembly: AlwaysLinkAssembly]`. `ReadCloudAsync` must return `Error`, not `Missing`,
  when a file exists but cannot be read.
- A store that settles upload conflicts itself must set `CloudRead.LostUpload`, or a save made offline is overwritten without asking.
- Tests: replace `PlatformService.Providers` with a fake provider (see `Tests/EditMode`).
