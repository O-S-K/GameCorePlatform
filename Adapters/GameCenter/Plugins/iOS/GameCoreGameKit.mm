// Called by GameKitBridge.cs. One function for every request; each request is answered exactly once, on the main thread.
#import <GameKit/GameKit.h>
#import <UIKit/UIKit.h>

#if !__has_feature(objc_arc)
#error This file needs -fobjc-arc (set in the import settings of GameCoreGameKit.mm).
#endif

typedef void (*GameKitReply)(int request, const char *json, const char *error);
typedef void (^Answer)(NSArray *items, NSError *error);

extern "C" UIViewController *UnityGetGLViewController(void);

static NSError *Problem(NSString *text)
{
    return [NSError errorWithDomain:@"GameCore" code:1 userInfo:@{NSLocalizedDescriptionKey : text}];
}

API_AVAILABLE(ios(14.0))
static Answer MakeAnswer(int request, GameKitReply reply)
{
    return ^(NSArray *items, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            GKLocalPlayer *me = [GKLocalPlayer localPlayer];
            NSDictionary *body = @{
                @"player" : me.isAuthenticated ? (me.gamePlayerID ?: @"") : @"",
                @"playerName" : me.isAuthenticated ? (me.displayName ?: @"") : @"",
                @"cloud" : @([[NSFileManager defaultManager] ubiquityIdentityToken] != nil),
                @"items" : items ?: @[]
            };
            NSData *data = [NSJSONSerialization dataWithJSONObject:body options:0 error:nil];
            NSString *json = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
            reply(request, json.UTF8String, error == nil ? NULL : error.localizedDescription.UTF8String);
        });
    };
}

// ---- Sign-in ----------------------------------------------------------------------------------------------------------

static UIViewController *s_signInScreen; // given by GameKit when the player has to sign in
static Answer s_signingIn;

API_AVAILABLE(ios(14.0))
static void FinishSignIn(NSError *error)
{
    Answer answer = s_signingIn;
    s_signingIn = nil;
    if (answer != nil) answer(nil, error);
}

API_AVAILABLE(ios(14.0))
static void ShowSignInScreen()
{
    UIViewController *screen = s_signInScreen;
    s_signInScreen = nil;
    [UnityGetGLViewController() presentViewController:screen animated:YES completion:nil];
}

API_AVAILABLE(ios(14.0))
static void Start(bool interactive, Answer answer)
{
    if ([GKLocalPlayer localPlayer].isAuthenticated) { answer(nil, nil); return; }

    FinishSignIn(Problem(@"Another sign-in was started"));
    s_signingIn = answer;
    static bool started, wantsScreen;
    wantsScreen = interactive;
    if (started)
    {
        // GameKit calls the handler again when its screen closes.
        if (interactive && s_signInScreen != nil) ShowSignInScreen();
        else FinishSignIn(Problem(@"Sign in to Game Center in the Settings app"));
        return;
    }
    started = true;
    [GKLocalPlayer localPlayer].authenticateHandler = ^(UIViewController *screen, NSError *error) {
        s_signInScreen = screen;
        if (screen == nil) { FinishSignIn(error); return; }
        if (wantsScreen && s_signingIn != nil) ShowSignInScreen();
        else FinishSignIn(Problem(@"The player has to sign in"));
    };
}

// ---- Achievements and scores --------------------------------------------------------------------------------------------

API_AVAILABLE(ios(14.0))
static void LoadAchievements(Answer answer)
{
    [GKAchievementDescription loadAchievementDescriptionsWithCompletionHandler:^(NSArray<GKAchievementDescription *> *all, NSError *error) {
        if (error != nil) { answer(nil, error); return; }
        // Contains only the ones with progress.
        [GKAchievement loadAchievementsWithCompletionHandler:^(NSArray<GKAchievement *> *reported, NSError *reportedError) {
            if (reportedError != nil) { answer(nil, reportedError); return; }
            NSMutableSet *completed = [NSMutableSet set];
            for (GKAchievement *a in reported)
                if (a.isCompleted && a.identifier != nil) [completed addObject:a.identifier];
            NSMutableArray *items = [NSMutableArray array];
            for (GKAchievementDescription *d in all)
                if (d.identifier != nil) [items addObject:@{@"id" : d.identifier, @"done" : @([completed containsObject:d.identifier])}];
            answer(items, nil);
        }];
    }];
}

API_AVAILABLE(ios(14.0))
static void Unlock(NSString *identifier, Answer answer)
{
    GKAchievement *achievement = [[GKAchievement alloc] initWithIdentifier:identifier];
    achievement.percentComplete = 100;
    achievement.showsCompletionBanner = YES;
    [GKAchievement reportAchievements:@[ achievement ] withCompletionHandler:^(NSError *error) { answer(nil, error); }];
}

API_AVAILABLE(ios(14.0))
static void LoadScores(NSString *identifier, NSInteger count, int range, Answer answer)
{
    [GKLeaderboard loadLeaderboardsWithIDs:@[ identifier ] completionHandler:^(NSArray<GKLeaderboard *> *found, NSError *error) {
        GKLeaderboard *board = found.firstObject;
        if (board == nil) { answer(nil, error ?: Problem(@"Game Center has no such leaderboard")); return; }

        GKLeaderboardPlayerScope scope = range == 2 ? GKLeaderboardPlayerScopeFriendsOnly : GKLeaderboardPlayerScopeGlobal;
        void (^load)(NSInteger) = ^(NSInteger first) {
            [board loadEntriesForPlayerScope:scope timeScope:GKLeaderboardTimeScopeAllTime range:NSMakeRange(first, count)
                           completionHandler:^(GKLeaderboardEntry *mine, NSArray<GKLeaderboardEntry *> *entries, NSInteger total, NSError *loadError) {
                if (loadError != nil) { answer(nil, loadError); return; }
                NSString *me = [GKLocalPlayer localPlayer].gamePlayerID;
                NSMutableArray *items = [NSMutableArray array];
                for (GKLeaderboardEntry *e in entries)
                    [items addObject:@{@"rank" : @(e.rank), @"score" : @(e.score), @"name" : e.player.displayName ?: @"",
                                       @"me" : @([e.player.gamePlayerID isEqualToString:me])}];
                answer(items, nil);
            }];
        };
        if (range != 1) { load(1); return; }
        // Around the player: find their rank first.
        [board loadEntriesForPlayerScope:scope timeScope:GKLeaderboardTimeScopeAllTime range:NSMakeRange(1, 1)
                       completionHandler:^(GKLeaderboardEntry *mine, NSArray<GKLeaderboardEntry *> *entries, NSInteger total, NSError *rankError) {
            if (rankError != nil) answer(nil, rankError);
            else load(mine == nil ? 1 : MAX((NSInteger)1, mine.rank - count / 2));
        }];
    }];
}

// ---- Overlay ------------------------------------------------------------------------------------------------------------

@interface GameCoreOverlay : NSObject <GKGameCenterControllerDelegate>
@property(nonatomic, copy) Answer closed;
@end

static GameCoreOverlay *s_overlay; // GameKit keeps its delegate weakly

@implementation GameCoreOverlay
- (void)gameCenterViewControllerDidFinish:(GKGameCenterViewController *)screen
{
    [screen dismissViewControllerAnimated:YES completion:nil];
    self.closed(nil, nil);
    s_overlay = nil;
}
@end

API_AVAILABLE(ios(14.0))
static void ShowAchievements(Answer answer)
{
    if (UnityGetGLViewController().presentedViewController != nil) { answer(nil, Problem(@"Another screen is open")); return; }
    s_overlay = [GameCoreOverlay new];
    s_overlay.closed = answer;
    GKGameCenterViewController *screen = [[GKGameCenterViewController alloc] initWithState:GKGameCenterViewControllerStateAchievements];
    screen.gameCenterDelegate = s_overlay;
    screen.modalPresentationStyle = UIModalPresentationFullScreen; // a swipe would close it without telling the delegate
    [UnityGetGLViewController() presentViewController:screen animated:YES completion:nil];
}

// ---- Cloud saves ----------------------------------------------------------------------------------------------------------

// The versions of the last read, which "resolve" picks from.
static NSMutableDictionary<NSString *, NSArray<GKSavedGame *> *> *s_saves;
static NSMutableDictionary<NSString *, NSArray *> *s_contents;

API_AVAILABLE(ios(14.0))
static void ReadSaves(NSString *name, Answer answer)
{
    [[GKLocalPlayer localPlayer] fetchSavedGamesWithCompletionHandler:^(NSArray<GKSavedGame *> *all, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            if (error != nil) { answer(nil, error); return; }
            NSMutableArray<GKSavedGame *> *saves = [NSMutableArray array];
            NSMutableArray *contents = [NSMutableArray array];
            for (GKSavedGame *save in all)
                if ([save.name isEqualToString:name]) { [saves addObject:save]; [contents addObject:[NSNull null]]; }

            __block NSError *problem = nil;
            dispatch_group_t group = dispatch_group_create();
            for (NSUInteger i = 0; i < saves.count; i++)
            {
                dispatch_group_enter(group);
                [saves[i] loadDataWithCompletionHandler:^(NSData *data, NSError *loadError) {
                    dispatch_async(dispatch_get_main_queue(), ^{
                        if (data != nil) contents[i] = data;
                        else problem = loadError ?: Problem(@"The save could not be loaded");
                        dispatch_group_leave(group);
                    });
                }];
            }
            dispatch_group_notify(group, dispatch_get_main_queue(), ^{
                if (problem != nil) { answer(nil, problem); return; }
                if (s_saves == nil) { s_saves = [NSMutableDictionary dictionary]; s_contents = [NSMutableDictionary dictionary]; }
                s_saves[name] = saves;
                s_contents[name] = contents;
                NSMutableArray *items = [NSMutableArray array];
                for (NSUInteger i = 0; i < saves.count; i++)
                    [items addObject:@{@"data" : [(NSData *)contents[i] base64EncodedStringWithOptions:0],
                                       @"time" : @(saves[i].modificationDate.timeIntervalSince1970)}];
                answer(items, nil);
            });
        });
    }];
}

API_AVAILABLE(ios(14.0))
static void ResolveSave(NSString *name, int mine, int chosen, Answer answer)
{
    NSArray<GKSavedGame *> *saves = s_saves[name];
    if (mine < 0 || chosen < 0 || (NSUInteger)MAX(mine, chosen) >= saves.count) { answer(nil, Problem(@"Read the save first")); return; }
    // Only these two: GameKit keeps the versions that are not in the list.
    NSArray *settled = mine == chosen ? saves : @[ saves[mine], saves[chosen] ];
    [[GKLocalPlayer localPlayer] resolveConflictingSavedGames:settled withData:s_contents[name][chosen]
                                            completionHandler:^(NSArray<GKSavedGame *> *left, NSError *error) { answer(nil, error); }];
}

// ---- Entry ----------------------------------------------------------------------------------------------------------------

extern "C" void GameCoreGameKit(int request, const char *method, const char *text, int a, int b, const void *bytes, int length, GameKitReply reply)
{
    if (@available(iOS 14.0, *))
    {
        Answer answer = MakeAnswer(request, reply);
        NSString *what = @(method);
        NSString *name = text == NULL ? @"" : @(text);
        if ([what isEqualToString:@"start"]) Start(a != 0, answer);
        else if ([what isEqualToString:@"achievements"]) LoadAchievements(answer);
        else if ([what isEqualToString:@"unlock"]) Unlock(name, answer);
        else if ([what isEqualToString:@"submit"])
            [GKLeaderboard submitScore:a context:0 player:[GKLocalPlayer localPlayer] leaderboardIDs:@[ name ]
                     completionHandler:^(NSError *error) { answer(nil, error); }];
        else if ([what isEqualToString:@"scores"]) LoadScores(name, a, b, answer);
        else if ([what isEqualToString:@"overlay"]) ShowAchievements(answer);
        else if ([what isEqualToString:@"read"]) ReadSaves(name, answer);
        else if ([what isEqualToString:@"resolve"]) ResolveSave(name, a, b, answer);
        else if ([what isEqualToString:@"write"])
            [[GKLocalPlayer localPlayer] saveGameData:[NSData dataWithBytes:bytes length:length] withName:name
                                    completionHandler:^(GKSavedGame *saved, NSError *error) { answer(nil, error); }];
        else answer(nil, Problem(@"Unknown request"));
    }
    else reply(request, "{}", "Game Center needs iOS 14");
}
