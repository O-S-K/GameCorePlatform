# GameCore Platform

Achievements, leaderboards, cloud saves and the store overlay behind one interface (`com.gamecore.platform`).

- **Steam adapter**, compiled when [Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET) is installed.
- **Google Play Games adapter** for Android, compiled when [Google's plugin](https://github.com/playgameservices/play-games-plugin-for-unity)
  version 2 is installed.
- **Game Center adapter** for iOS 14 and newer, with cloud saves in the player's iCloud. Nothing else to install.
- **Local fallback** in the Editor, without a store and until the player is signed in: the same calls work, achievements and best
  scores stay on the device, and the achievements are given to the store as soon as it runs. Best scores are not.
- **Cloud saves that do not lose progress**: it remembers what was last synchronized, so it can tell an old copy from a real conflict.

Epic, GOG and consoles have no adapter yet; implement `IPlatformProvider` for them.

## Install

Needs GameCoreFramework and UniTask.

```json
"com.gamecore.platform": "https://github.com/O-S-K/GameCorePlatform.git"
```

The Platform Settings asset (also in the GameCore Hub, *Packages > Platform*) shows what Steam and Google Play Games still need, with a button to
fix it. In Play Mode it can unlock an achievement and send a score.

### Steam

```json
"com.rlabrecque.steamworks.net": "https://github.com/rlabrecque/Steamworks.NET.git?path=/com.rlabrecque.steamworks.net#2025.165.0"
```

1. *Create > GameCore > Platform Settings* and enter your **Steam App ID** (480 is Valve's test app).
2. Add **GameCore/Platform Installer** next to your `GameCoreRoot` and assign the settings.
3. To run in the Editor, keep the Steam client open and put the App ID in `steam_appid.txt` in the project folder.

### Google Play Games

1. Create the game's Play Games Services in the Play Console, and turn on **Saved Games** there if you use cloud saves.
2. Import Google's `.unitypackage` (2.x) and run its *Window > Google Play Games > Setup > Android setup*.
3. Add `GAMECORE_GOOGLE_PLAY` to *Player Settings > Android > Scripting Define Symbols*. (Not needed when the plugin sits in `Packages`.)
4. Google makes up its own ids (`CgkI...`). In **Platform Settings > Google Play Ids**, connect them to the ids your game uses.
5. Add **GameCore/Platform Installer** as above. With *Minify* on, also add the plugin's `Proguard/games.txt` to your ProGuard file.

### Game Center

1. In App Store Connect, turn on Game Center for the app and add the achievements and leaderboards, with the ids your game uses.
2. Turn on **Use Game Center** in the Platform Settings, and add **GameCore/Platform Installer** as above.
3. In the Xcode project (target *Unity-iPhone*, *Signing & Capabilities*), add **Game Center**. For cloud saves also add **iCloud**, tick
   *iCloud Documents* and choose a container. Do this again when Unity makes a new Xcode project instead of appending to the old one.

Cloud saves also need the player to have iCloud Drive on; otherwise syncing returns `Unavailable`. After the player has refused to sign in, iOS may
not show its screen again: `SignInAsync` then returns false, and they have to sign in to Game Center in the Settings app.

### Signing in on mobile

Google and Apple sign the player in when the game starts, which takes a moment. Scores and cloud saves wait for it. If it did not work, show a
button:

```csharp
signInButton.SetActive(!platform.IsSignedIn);            // again on PlatformSignedInEvent
bool ok = await platform.SignInAsync();                  // opens the store's screen
```

After a late sign-in (`PlatformSignedInEvent`), call `SyncSaveAsync` again. Google returns at most 25 leaderboard rows, and asks the player for
permission at the first request for friends' scores. Both only run on a device: the Editor stays local.

## Use

```csharp
using GameCore.Platforms;

var platform = Core.Get<IPlatformService>();
platform.UnlockAchievement("FIRST_WIN");                 // the API name from Steamworks
await platform.SubmitScoreAsync("Endless", score);
var top = await platform.GetScoresAsync("Endless", PlatformScoreRange.Friends);
Core.Events.Subscribe<PlatformOverlayEvent>(e => Core.Time.SetPaused(e.IsOpen));
```

## Cloud saves

```csharp
// before loading, and again after saving
var status = await platform.SyncSaveAsync("player", async conflict =>
{
    bool cloud = await AskPlayer($"Use the cloud save from {conflict.CloudTimeUtc.ToLocalTime():g}?");
    return cloud ? CloudChoice.KeepCloud : CloudChoice.KeepLocal;
});
var save = Core.Storage.Load<SaveData>("player");
```

| Since the last sync | Result |
|---|---|
| Nothing changed | `UpToDate` |
| Only this computer | `Uploaded` |
| Only the cloud | `Downloaded`: load the save again |
| Both, or first sync with two different saves | your callback decides; without one, `Conflict` and nothing changes |
| Two devices uploaded while offline (Google, Game Center) | your callback decides, as above |
| An error on either side | `Failed`, nothing is replaced |

To let the player start over, save a new empty save instead of deleting the file: a missing save is downloaded again.
Pass the same `StorageOptions` you save with. Flush `IAutoSaveService` first if the save uses it. Do not also turn on Steam Auto-Cloud for
the same files. If several people share one computer, put `platform.PlayerId` in the save's `SubFolder`.
