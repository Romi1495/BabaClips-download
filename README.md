# BabaClips

A small Windows game recorder. It sits in the tray, keeps the last 30 seconds of your game in memory, and saves them when you press tilde (`~`, the key left of 1). Or it records every game from start to finish, and tilde bookmarks the moments you want to find again.

## Download

Get [`BabaClips-Setup.exe`](https://github.com/Romi1495/BabaClips-download/releases/latest/download/BabaClips-Setup.exe), open it and press **Install**. It's for Windows 11 or Windows 10 version 2004 and later, installs for your Windows account only, and needs no administrator rights. Opening a newer one updates BabaClips, but usually you don't need to: it tells you about new versions itself. To remove it, use **Installed apps** in Windows' Settings. Clips and settings stay.

The app isn't signed, so the first time Windows says it protected your PC. If you trust it, choose **More info** and then **Run anyway**. Where Windows 11's Smart App Control is on, it's blocked, and Windows has no way to allow just one program.

## Setup

This is for building it yourself.

You need Windows 11 or Windows 10 version 2004+, the [.NET 10 SDK](https://dotnet.microsoft.com/download), git, and the [Visual C++ x64 runtime](https://aka.ms/vs/17/release/vc_redist.x64.exe) (most gaming PCs already have it; `setup.ps1` checks).

```powershell
powershell -ExecutionPolicy Bypass -File setup.ps1
.\install
```

`setup.ps1` downloads a pinned OBS release (about 235 MB), verifies its hash and keeps the 52 MB that recording needs. It also gets `WebView2Loader.dll`, a 0.2 MB file from Microsoft that the clip window needs.

`install` builds BabaClips, puts it in `%LOCALAPPDATA%\Programs\BabaClips` (or the folder you chose in the installer), adds it to the Start menu and starts it. It only affects your Windows account and doesn't need administrator rights.

| | |
|---|---|
| `.\install` | Install, or update after a change. It closes every running BabaClips first, which also stops uploads and a `.\site` preview, and opens the clip window at the end. It refuses while a game is being captured or the website is being published |
| `.\install -Startup` | The same, and BabaClips starts with Windows from now on, with only its tray icon |
| `.\install -NoStartup` | The same, and it no longer starts with Windows |
| `.\install -Administrator` | The same, and BabaClips runs as administrator from now on. Windows asks once. `-NoAdministrator` undoes it |

If the build fails, the installed copy stays as it was. Opening BabaClips from the Start menu shows the clip window, whether or not it's already running. To remove it, first turn off **Run as administrator** in Settings if you use it, quit BabaClips from the tray, then delete that folder and the BabaClips shortcut in the Start menu, plus the one in `shell:startup` if you used `-Startup`. Your clips and settings are elsewhere and stay.

While working on the code, `dotnet run -c Release` still runs it straight from this folder. Quit the installed one first, because only one can run at a time.

**First test:** right-click the tray icon, choose **Capture desktop**, wait for the frame around the icon to turn green, then press tilde. A small popup says "Clip saved". The sound that goes with it only plays in games. After that, try a game.

## Clips or full recordings

**What to record** at the top of Settings has two ways of recording, one at a time:

- **Clips.** The last 30 seconds stay in memory and tilde saves them.
- **Full recordings with bookmarks.** Every game is recorded from start to finish, and tilde marks the moment. Nothing is held in memory for clips.

Switching never touches what you already recorded. If you switch during a recording, it applies once that ends. With full recordings, `Ctrl+F9` stops the recording and starts a new one. While it's stopped, tilde has nothing to mark, so the popup says that nothing is being recorded.

## Using it

| Frame around the tray icon | Meaning |
|---|---|
| Grey, and the cat too | Waiting for a game, or a full recording you stopped |
| Green | Buffering, tilde saves a clip |
| Red | Recording to disk. Tilde adds a bookmark if you chose full recordings, and saves a clip if not |

- Capture starts when a listed game comes to the foreground and stops when it closes. To add a game, switch to it once, then choose **Always capture ...** in the tray menu.
- Tilde saves a clip or adds a bookmark, also while Shift or Ctrl is held. Ctrl+F9 starts or stops a full recording. The keys only do this while the captured game is in front, so they work normally in your other programs.
- Once the clip is really on disk, a small popup shows at the top left of the game for 2 seconds and a short sound plays. If it couldn't be saved, the popup has a red cross and says why, and a lower sound plays. Each has a switch in **Settings**; turning one on shows or plays it once. Change the volume in Windows' volume mixer, under BabaClips.
- The same popup says **BabaClips is ready to clip** or **BabaClips is recording your session** once per game, when capture has really started and the game is in front. It makes no sound, and the popup's switch turns it off too.
- Every popup slides in from the left and out again, unless animations are off in Windows' settings.
- The popup never takes focus, clicks go through it, and neither ends up in recordings of a game. A game in exclusive fullscreen covers the popup, so there the sound tells you. While every sound on the PC is recorded, which is always so when you capture the desktop, the sound stays off. Capturing the desktop also hides the popup from the recording.
- Files go to `Videos\BabaClips\<game>`. Audio track 1 is the full mix; the tracks after it are the game, voice chat and microphone separately. Shared clips only have track 1, so nobody can take your microphone out of one. With **Record all sound on this PC**, the mix is everything Windows plays on its default sound device plus your microphone, and all that sound also has a track of its own, before the microphone's.

## Viewing, trimming and combining

The box at the bottom of the list, or at the top right in the library, says what is being captured, with a button to record or stop. **Settings** is the gear right of the search.

**The clip list** is a grid of pictures beside the player: three columns in a wide window, two in a normal one, and one clip per row when the window gets narrow. **Library**, the four squares beside the gear, opens the same list over the whole window. The button at the end of that line hides the list and leaves a narrow strip to bring it back. Click a clip in the library to open it in the player, or press Esc to go back to the one you had open. While you drag the scroll bar or scroll quickly, the date of the clips you're passing shows at the top.

Left-click the tray icon. Point at the picture for play, the time, a timeline of the whole recording, the volume and fullscreen. Drag the amber handles, or press **Start here** and **End here** (I and O), which follow the white line on the filmstrip, at the frames you want. Then press **Trim**: it makes a new clip, opens it and keeps the original. **Share**, at the top right, uploads it, and nothing is uploaded before you press that. Share is grey while you have a trim you haven't made yet. Every recording opens with all of it selected. Sharing takes up to 10 minutes of video, and asks first when the upload is over 500 MB. Trims aren't re-encoded, so they take a moment and lose no quality.

| Key | |
|---|---|
| Space | Play or pause the trimmed part |
| Left, Right | Back or forward 5 seconds. With Shift, one second |
| , and . | Back or forward one frame, and pause |
| I, O | Start or end the trim here |
| Up, Down | Previous or next clip |
| Shift-click, Ctrl-click | In the list: select everything from the last clip you clicked, or add and take out one. Esc clears the selection |
| L | Hide or show the clip list |
| G | Open or close the library. In it, the arrow keys, Home and End move between clips, Enter opens one, and Ctrl-click can select a single clip |
| Side buttons of the mouse, or Alt with Left or Right | Back and forward between the clips you picked, the library and Settings, as on the web |
| Delete | Move to the Recycle Bin. With several clips selected it asks first. For a shared clip it asks first, and can remove the link too |
| B | Next bookmark or game event. With Shift, the previous one |
| T | Trim around the one you're at |
| F, or double-click the picture | Fullscreen, and back. Esc also leaves |
| M | Mute, or turn the sound back on |
| Ctrl+F | Search the clips. Esc closes it |
| Mouse wheel on the filmstrip | Zoom, for long recordings. With Shift, move along |

Full recordings show up here too, so you can cut clips from a whole session.

**Combining clips.** Select two or more clips and press the orange **Combine**. Drag them into order, or click one and move it with the up and down arrows, then press **Combine**. You get one new clip, and the originals stay as they are. The clips are copied without losing quality, except the first moments of a trim, up to a second or so, which are encoded again so that the join is clean. Clips only fit together if they have the same picture size, picture settings and sound settings; the window leaves out the others and says why. H.265 clips can't be combined. The new clip keeps the characters and bookmarks, has the separate audio tracks that all of the clips have, and the storage limit never deletes it.

**How loud each sound is.** Press **Sound** to set the game, Discord and your microphone apart, from silent to twice as loud, for this clip only. You hear it while you move the sliders. **Save copy** (or **Trim**) makes a new clip with that sound, which you can then share, and leaves the original as it is. If the clip was recorded with **Record all sound on this PC**, the game and Discord can't be told apart, so there is one slider for the PC and one for your microphone. The new clip holds only the finished sound, so its levels can't be changed again; go back to the original for that. A link you shared before keeps its old sound. Clips without separate tracks, such as those from Medal, don't have the button.

Your bookmarks are the purple ribbons above the filmstrip. Click one to jump to it, or step through them with the arrows above the strip. **Trim around it**, beside **End here**, then selects the seconds before it, as many as `ClipSeconds` says, plus 5 after it, and zooms in so you can adjust the ends. **Trim** shows how long the new clip will be, and **Undo** beside it goes back to the whole recording. Trims keep the bookmarks inside them. Bookmarks are kept in `%LOCALAPPDATA%\BabaClips\bookmarks.json` by file name, so they stay with a recording when you move the clips folder, but not if you rename the file.

**Game icons.** The Game menu and Settings show each game's own icon. BabaClips downloads it from Medal's site once, while the clip window is open and no game is on, and keeps it in `icons` next to the settings. Medal then sees your internet address and which icons you asked for. A game Medal doesn't know gets the icon of its program after you've recorded it, and otherwise its letters.

**Game events.** Full recordings of League of Legends also mark what happened, without you pressing anything: your kills, deaths and assists, double to penta kills, dragons, the Rift Herald and Baron. A kill is a pair of crossed swords, with a number for a double kill or more. Blue is good for you or your team, red is your death or the other team's. **Hide events** above the filmstrip hides them, and **Show events** brings them back, and your own bookmarks always stay. Where icons would overlap, the less important ones are dots until you zoom in. Point at one to see what it is and when it happened. Clicking one starts 5 seconds before it, and for a double kill or more, 5 seconds before its first kill. **Trim around it** keeps 10 seconds before and 5 after. Trims and combined clips keep the events inside them. Recordings from before this version have none.

BabaClips reads them from the [Live Client Data API](https://developer.riotgames.com/docs/lol#game-client-api_live-client-data-api) that League offers on your own PC, every 5 seconds and only during a full recording. They're kept in `%LOCALAPPDATA%\BabaClips\events`, one small file per recording, without any player's name.

Two buttons above the list filter it by game and by type of recording. With many games, open the first one and type part of a name.

The magnifying glass next to them opens the search. Where the list is narrower, it opens over those two buttons. It looks at titles, characters, games and dates as you type, and every word has to fit: `ahri december`, `siege yesterday`, `2023-06`. Filters that are on still count. Where the field covers them it shows them, and a click on one takes it off. The up and down arrows go through the results, and Enter opens one and gives the keys back to the player.

Each clip has a small tag for its game; point at the tag for the full name. Each clip is named after the character you played, and full recordings also show your kills, deaths and assists. Where that isn't known, you see the time instead.

| Game | Character and score |
|---|---|
| League of Legends | From the game while you play. Clips made earlier get the champion from League's own logs, which don't hold a score |
| Rainbow Six Siege | From the replays Siege saves after each round, once you've closed the game. Older clips get theirs too, as long as Siege still has the replay. The score covers the rounds you recorded |
| Deadlock | From [deadlock-api.com](https://deadlock-api.com), a community site that knows most matches but not all. It's sent your public Steam ID; **Show your hero on Deadlock clips** in Settings turns that on or off, and it's off in a new install. Names show up some time after the match, and older clips get theirs too |
| Others | Not available, so they show the time |

League of Legends recordings, clips and trims also have a button under the video that opens the match on [op.gg](https://op.gg) in your browser. OP.GG gets a match once someone updates the profile of a player in it. It only tells BabaClips about your last 20 games, so press the button while a match is recent: BabaClips then remembers it. If it can't find the match, your OP.GG profile opens. BabaClips gets the match and your Riot ID from League's own logs, which League deletes after some days, so older clips may not have the button, and the Practice Tool has none. OP.GG is asked when you press the button and when you share a clip (see **Match links on shared clips** under Sharing), and gets your Riot ID.

Deadlock recordings, clips and trims have one with [Statlocker](https://statlocker.gg)'s icon, as soon as deadlock-api.com lists the match. So it needs **Show your hero on Deadlock clips** too. If a recording holds several matches, it opens the one at the point you're watching. Statlocker doesn't have every match.

The names are kept in `%LOCALAPPDATA%\BabaClips\characters.json`. The files themselves aren't renamed.

Under the video, a clip is called by its character and score, like "Jhin 10/0/6", or by its game and time. Friends see the character and score as the title too when you share it. To give it a title of its own, click the name or the pencil, type and press Enter. It shows first in the list, with the character after it, and it's the title of the page when you share the clip. After sharing, a new title only changes the list. A title you type just before trimming goes to the new clip, and the original goes back to what it was called. Once you open another clip, the library or Settings, or close the window, the title belongs to the clip you gave it to, and later trims start with a copy of it. Titles are kept in `titles.json` in the same folder.

The two lists above the clips narrow them down by game and by type: full recordings, clips as the clip key saved them, trimmed clips, combined clips or shared clips. Shared means it has a link, so a trim you shared is under both trimmed and shared.

## Importing clips from Medal

Open **Settings**, then **App**, and choose **Import old clips from Medal**. BabaClips reads Medal's settings to find its folder. If it can't, it asks you for it: in Medal, the folder is in Settings under PC Storage. It then says how many clips there are and how much space they take, and imports nothing until you confirm.

Every clip you **posted on Medal** is ticked at first, with the file on this PC if there is one. Posts that are only on Medal are downloaded from their public pages on medal.tv, one at a time and never while you play. That's the clip as you posted it, without Medal's watermark. BabaClips doesn't sign in, sends nothing about you, and doesn't go online before you press Import. The window says how many clips it will download and roughly how much that is. Medal doesn't offer this officially, so it may stop working; posts it couldn't get are listed in Settings, and importing again tries them again.

You can add the ones you saved with a key but never posted, the ones Medal recorded automatically (full recordings and its automatic clips), and the ones Medal has no details on. A slider sets the longest video to bring in, from 30 seconds to any length, starting at 10 minutes. The window always says how many clips are left out. Clips that Medal uploaded by itself but you never posted don't count as posted. If Medal's list of clips can't be read, everything is included and BabaClips says so.

- **On the same drive** the clips take no extra space. Both apps get a name for the same file (a hard link), so a clip you delete in one stays in the other. The space is only freed once it's gone from both.
- **On another drive**, or one that isn't formatted as NTFS, they're copied, and each copy is compared with the original. This waits while you play. If what you chose doesn't fit, BabaClips says so and waits for a shorter length.

Medal's own files are never changed, and nothing is uploaded. Clips keep their game and date. For most downloaded posts that's the date you posted them, because Medal doesn't say when you played. Recordings over 10 minutes become full recordings. The titles you gave clips on Medal come along, and so do the champion and score of some League clips. Titles that Medal made up, like "Untitled", don't.

A bar in Settings fills with the number of clips imported, like "175 of 351". Clips from earlier imports count too, so it carries on where it was. It turns grey while a game holds it up, and the yellow part is clips that couldn't be imported.

Medal saves many clips in H.265, a format that Edge and some other browsers play without a picture. When you first open or share one, BabaClips makes a copy in H.264 for that, which can take a few seconds. The clip itself doesn't change. The copies are in `%LOCALAPPDATA%\BabaClips\playable`, take at most 5 GB, and can be deleted at any time.

Imported clips have `(Medal)` in their name. They don't count toward the storage limit and it never deletes them. Trims you make from them do count, like any trim.

If you imported more than you wanted, choose the import again. Clips from before that don't fit your choice can be taken out there. That only removes them from BabaClips, and only if Medal still has them. Shared clips, renamed clips and trims you made stay.

Importing again only adds what's new, also when you make a wider choice, so clips you deleted in BabaClips stay gone. To bring those back, delete `%LOCALAPPDATA%\BabaClips\medal-imported.txt` and import again. That adds a second copy of clips you've renamed since.

MKV files and damaged files are left out, and BabaClips says how many.

## Sharing clips

Use **Share** in the clip window, or right-click the tray icon and open **Share a clip**. Picking a new clip uploads it and copies its link; picking one that's already uploaded just copies the link. Uploads only start when you ask, so they never compete with a match for bandwidth.

**Several at once.** With two or more clips selected, **Share**, **Combine** and **Delete** take the place of the filters above the list. **Share** says how much it will upload, leaves out anything over 10 minutes or already shared, and checks the space for shared clips first. The clips go up one after another, and the next one waits while a game is captured. You can close the window meanwhile. At the end all the links are on your clipboard, one per line. For clips that are all shared already, the button copies their links.

One-time setup, after deploying `cloud/babaclips.yaml`:

1. In the AWS console, open **IAM > Users**, choose the user the stack created, then **Security credentials > Create access key** (choose *Application running outside AWS*) and **Download .csv file**.
2. In Settings, under **Sharing**, choose **Choose key file** and pick that file. Pressing **Share** without a key asks for it too, and so does **Connect to share clips...** in the tray menu.
3. Delete the file. BabaClips keeps its own copy, encrypted for your Windows account.

Each clip becomes `v/ID.mp4`, `t/ID.jpg`, `d/ID.json` (title, date and match) and a page at `/ID`. The original on your PC is never changed. **Unshare** in the clip window takes them all down; the link stops working within 5 minutes, and saved copies of the video on CloudFront expire within a day. Settings shows how much of the space for shared clips is used, and asks AWS for it each time it opens.

**Match links on shared clips.** The page of a League or Deadlock clip gets a button that opens the match on OP.GG or Statlocker, if the clip shows one match. Anyone with the clip's link can then find your account and see who else played. It's on by default; turn it off in Settings, under **Sharing**, and nothing about the match is uploaded. The switch counts for clips you share from then on, so to take the button off a clip, unshare it and share it again. OP.GG often doesn't have a match yet when you share. Then the button is added later, when the BabaClips window is open and no game is being captured, for up to 7 days.

## Giving BabaClips to friends

Each friend gets the installer and a key of their own. Never give anyone your own key: it can delete every clip and change the website.

**A key for a friend.** `cloud/babaclips.yaml` makes ten users for this, `0a` to `0h`, `0j` and `0k`, all without a key. In the AWS console, open **IAM > Users**, choose one that nobody has yet, then **Security credentials > Create access key**, and send the .csv file privately. The installer asks for it, and it can be added later in Settings, under **Sharing**. Add a tag with the friend's name, so you know who has which. All their links start with that code, like `babaclips.com/0a…`. AWS lets their key add, replace and remove only those, and list only those videos.

**Cutting one off.** Delete that access key. Their clips stay online and everyone else's key keeps working.

**Costs.** The app stops a friend at 10 GB (`FriendLimitGb`), but AWS doesn't check that. Once the month's bill passes $5, a budget rule blocks uploads with friends' keys. That can come hours late, because AWS works the bill out only a few times a day. Your own key keeps working.

**Publishing a version.** On GitHub, in the private repository, open **Actions > Publish a version > Run workflow**, and give it a higher number than the last one. It builds the download on a Windows machine, tries the installer there, removing BabaClips again included, copies this version's source to the public repository [BabaClips-download](https://github.com/Romi1495/BabaClips-download) without `CLAUDE.md` or the history, and makes a release with `BabaClips-Setup.exe` and a zip. The zip is what the Update button downloads, so both have to be there. Never change the public repository by hand, because the next version replaces everything in it. The source has to be there because OBS's licence asks for it.

It needs a token that may only write to the public repository. On GitHub, open **Settings > Developer settings > Personal access tokens > Fine-grained tokens** and make one with **Only select repositories** set to BabaClips-download and one permission, **Contents: Read and write**. Save it in the private repository under **Settings > Secrets and variables > Actions** as `PUBLIC_REPO_TOKEN`. When it expires, publishing stops with a message, and nothing else breaks.

`.\release 1.0` makes the same files in the `release` folder on your own PC, without putting anything online.

**The folder.** The installer proposes `%LOCALAPPDATA%\Programs\BabaClips` and lets you choose another. Opening it again shows the folder BabaClips is in, and choosing a different one moves it there, shortcuts included. BabaClips needs a folder of its own, outside Program Files, because it couldn't update itself there, and apart from your clips. Updating, moving and removing BabaClips only delete the files listed in `files.txt` in that folder, so anything you put there stays. `.\install` uses the same folder.

**Running as administrator.** It's off by default. The switch is in Settings under **App**, and the installer has a box for it. It makes a task in Windows' Task Scheduler that may start BabaClips with those rights, so Windows asks once and not at each start. Every normal start, also with Windows, goes through that task. The price: BabaClips and what it opens have full control of the PC, and because its folder is yours, any other program running under your account could change `BabaClips.exe` and get those rights too. In a folder you chose on another drive, other accounts on the PC often can as well. Drives you connected from another PC with a letter may not be visible to it either. So only turn it on if a game needs it.

**Updates.** Each time the clip window opens, a published copy asks GitHub for the newest version. If there is one, a green button shows at the bottom of the list, and in Settings under **App**, where you can also press **Check for updates** yourself. It downloads the new version, compares it with the SHA-256 that GitHub has for it, and puts it beside the installed one. Once no game is being captured and nothing is being trimmed, shared, moved or imported, BabaClips closes, the two folders swap names, and it opens again. If the new version doesn't start, the old one comes back. `%LOCALAPPDATA%\BabaClips\update-error.log` says why. A copy you built yourself with `.\install` has no version number and never updates itself, so use `git pull` and `.\install` there. Nor can a copy in a folder that needs administrator rights, such as Program Files. It says so and links to the download.

## Feature requests

**Request a feature** at the end of Settings opens a small form: what you'd like, and your name if you want. It works without a key. Each request becomes an issue in the private repository with the label "feature request", and holds the text, the name and the version of BabaClips. Everything a person wrote is in a code block, so @mentions, links and pictures in it do nothing.

The form sends to `babaclips.com/request`, where a small function on AWS (in `cloud/babaclips.yaml`) passes it on. The function holds the token for GitHub, so the app has no secret in it. It takes 2,000 characters per request and 30 requests a day from everyone together. At that size it costs nothing.

One-time setup:

1. On GitHub, open **Settings > Developer settings > Personal access tokens > Fine-grained tokens** and make a token with **Only select repositories** set to the private BabaClips repository and one permission, **Issues: Read and write**. Don't reuse the one for publishing.
2. In the AWS console, in US East (N. Virginia), open **CloudFormation**, choose the stack, then **Update** and replace the template with `cloud/babaclips.yaml`. Paste the token under `RequestsToken` and leave the other values as they are. In later updates, keep **Use existing value** there.
3. Send a request from Settings and look under **Issues**.

GitHub sends no notification for these, because they're made with your own token. When the token expires, the form says that requests can't be delivered and keeps what was typed. Make a new token and update the stack with it.

## Changing the website

The website is the plain HTML and CSS in `cloud/site`:

| File | |
|---|---|
| `style.css` | Colours and layout for the clip pages and "not found" |
| `home.css` | The same for the home page |
| `clip.html` | The page people see when they open a clip. BabaClips fills in `{{title}}`, `{{date}}` and so on |
| `index.html`, `404.html`, `icon.png` | The home page, the "not found" page and the icon |
| `fonts` | The home page's fonts, both free under the SIL Open Font License |
| `images` | The home page's pictures. A comment at the top of `index.html` lists their sizes. `card.jpg` is what Discord shows for a link to babaclips.com |

From this folder:

```powershell
.\site            # opens a preview with your newest clip, and refreshes as you save files
.\site publish    # puts it online and redraws every clip you've already shared
```

Put the stack's `DistributionId` in `settings.json` once, and changes show within seconds. Without it they take 5 minutes, sometimes longer. `publish` waits for them and ends with **PUBLISHED** once the new version is really online. Otherwise it says what didn't get there, and which clip pages it had to skip. The app itself doesn't need rebuilding or restarting. You can add images, scripts and fonts too; everything in the folder is published, apart from files whose names start with a dot.

To change the app's own window, edit `src/ui` and rebuild. All its colours are at the top of `app.css`. The app and tray icons are in `icons`, made from `cat.jpg` by `make.py`, which also makes the website's `icon.png`. `icons/games.txt.gz` says where Medal has each game's icon; run `python icons/games.py` before a release to add new games. The two sounds are in `sounds`, also made by a `make.py`.

## Settings

Open **Settings** at the bottom left of the clip window, or from the tray menu. Changes save as you make them and apply right away. Changing the picture or sound restarts capture, which empties the current replay buffer; during a full recording it waits until the recording ends.

The same settings, and a few rarely needed ones, are in `%LOCALAPPDATA%\BabaClips\settings.json`:

| Setting | Default | |
|---|---|---|
| `Games` | League, Siege, Deadlock, PoE 2, Minecraft | Executable names |
| `ClipSeconds` | 30 | 5 to 600, held in RAM (about 75 MB for 30 s) |
| `Fps` | 60 | |
| `MaxHeight` | 1080 | Taller screens are scaled down on the GPU. 0 keeps native |
| `Quality` | `standard` | `small`, `standard` and `high` follow the resolution and frame rate. `custom` uses `BitrateMbps` |
| `BitrateMbps` | 20 | Only for `custom` |
| `GpuIndex` | 0 | Which graphics card OBS runs on. 0 is the one with your main screen. In Settings if you have more than one |
| `Microphone`, `MicrophoneDevice` | true, `default` | `default` is the microphone Discord uses, or else the one Windows uses. In Settings you can choose another |
| `VoiceApp` | `Discord.exe` | Empty to turn off |
| `DesktopSound` | false | Every sound on the PC in recordings of a game, such as music and notifications. Only what plays on Windows' default sound device |
| `RecordFullSessions` | false | true is full recordings with bookmarks, false is clips |
| `FolderLimitGb` | half the free space, at most 500 | Set when BabaClips first starts. See below. At least 10. 0 removes the limit |
| `KeepSessionsDays` | 0 | Also deletes full recordings older than this, unless you shared them. 0 turns it off |
| `ClipHotkey`, `RecordHotkey` | `Tilde`, `Ctrl+F9` | Examples: `F8`, `Ctrl+Alt+C`, `Shift+Insert`, `Num5` |
| `ClipPopup`, `ClipSound` | true | What tells you a clip or bookmark was saved, or that it failed. The popup also says when capture starts |
| `ShowGameEvents` | true | Whether game events show, as last set with **Hide events** or **Show events** |
| `OutputFolder` | empty | Where clips are saved. Empty means `Videos\BabaClips` |
| `MatchLinks` | true | Put a button for the match on OP.GG or Statlocker on the pages of clips you share |
| `DeadlockNames` | false | Look up your Deadlock hero and score on deadlock-api.com |
| `ClipDomain` | `babaclips.com` | Used for new links |
| `DistributionId` | empty | Lets `.\site publish` clear CloudFront's old copies. It's under Outputs of the stack in CloudFormation |
| `StorageLimitGb` | 200 | Uploads stop here, about $4.60 a month. 0 removes the limit |
| `FriendLimitGb` | 10 | The same with a friend's key, counting only their own clips |

### Clips folder

The path at the top right of **Storage** in Settings shows where clips are saved. Click it to choose another folder. If you pick a drive, or a folder with other things in it, BabaClips makes its own `BabaClips` folder inside, so your other videos don't end up in the clip list.

BabaClips then asks whether your clips should move too.

- **Move them too** moves every clip and recording, keeping dates, character names and shared links. The storage section shows how far it is. On the same drive it takes a moment. To another drive, each file is copied, compared with the original, and only then deleted from the old folder.
- **Leave them there** changes nothing in the old folder. The clip list and the storage limit only cover the current folder, so choose the old one again to see those clips.

A move carries on after you close the window. Copying to another drive waits while a game is being captured. If you quit BabaClips or the PC loses power, the move continues the next time you open the window. If a file is open elsewhere, the drive is full, or the new folder has a different file with the same name, that clip stays where it is and Settings says why, with **Try again** and **Leave them there**.

A recording in progress finishes in the old folder, and moves after it ends if you chose to move your clips.

### Storage limit

When the clips folder grows past `FolderLimitGb`, BabaClips makes room by deleting, in this order:

1. The oldest full recordings.
2. The oldest clips you never shared, if that wasn't enough.

It never deletes trims, combined clips, shared files, files you've renamed, clips imported from Medal, the newest recording, clips from the last 24 hours, or whatever is open in the clip window. If the list of shared clips can't be read, it deletes nothing. Deleted files don't go to the Recycle Bin, since they'd still take up the space. Each one is noted in `%LOCALAPPDATA%\BabaClips\deleted.log`.

It checks when BabaClips starts, when a clip or recording is saved, when a game closes, when you change the limit, and every 5 minutes during a recording.

## How it works

The same exe runs as three processes, two of them only when needed:

- **Tray** (`BabaClips.exe`): icon, hotkeys and game detection through plain Win32 calls. Windows notifies it when the foreground window changes, so it doesn't poll while idle.
- **Engine** (`BabaClips.exe engine`): OBS's capture library through [ObsKit.NET](https://github.com/Segergren/ObsKit.NET). It exists only while capturing, so its memory and GPU resources are freed when the game closes, and a crash in it can't take the tray down.
- **Library** (`BabaClips.exe library`): the clip window. It serves the page in `src/ui` over localhost, protected by a random token, and shows it in its own window through WebView2, the version of Edge that Windows has for other programs. It exits a few seconds after the window closes. The page draws its own title bar and buttons. If WebView2 is missing, the page opens in an Edge window with the usual title bar, and `%LOCALAPPDATA%\BabaClips\window-error.log` says why.

**Quit** in the tray menu ends all three. It saves a recording in progress first, so the icon can stay a little longer. Uploads in progress stop.

The tray sends `clip`, `bookmark`, `record` and `stop` on the engine's stdin, and the engine answers with lines starting with `@`. Everything else goes to `%LOCALAPPDATA%\BabaClips\engine.log`.

Clips and full recordings share one video encoder: NVENC on NVIDIA cards, AMF on AMD, Quick Sync on Intel. With two cards, the one OBS runs on also encodes, so frames don't have to be copied to the other. NVENC gets its frames through system memory if OBS runs on another card. If an encoder doesn't start, the next card's is tried, and the CPU last. If it breaks during a game, capture restarts with the next one, which makes a second file in a full recording. Capture uses Windows Graphics Capture. OBS's game-hook files are never installed, so nothing is injected into games.

## Troubleshooting

- **Clips are black, on a PC with two graphics cards:** choose the other one under **Graphics card** in Settings.
- **A warning about the video encoder:** the encoder of the graphics card OBS runs on didn't work, so another card or the CPU does it, which costs some speed. Updating the graphics driver is the first thing to try. **Test graphics cards** in the tray menu shows what works.
- **Clips stutter while the game is smooth:** the GPU is probably at 100%. Cap the game's frame rate a little below its maximum.
- **Exclusive fullscreen games:** use borderless if the capture is black or frozen.
- **The clip key does nothing:** look for `Listening for` and `key pressed` lines in **Open log**. Some games, such as League of Legends, switch off Windows hotkeys, so BabaClips also listens through raw keyboard input. That in turn doesn't reach it from games running as administrator, which BabaClips warns about. League of Legends as administrator blocks both. Either stop the game from running as administrator, under Properties > Compatibility of its program, or turn on **Run as administrator** in BabaClips' Settings. Use that switch and not the Compatibility box on `BabaClips.exe`: with the box, Windows asks for permission at every start, and doesn't start BabaClips when you sign in. `Not listening` lines say which program was in front instead of the game.
- **Discord or the game goes silent when a game starts:** a Bluetooth headset does that when its microphone is opened. With **Microphone** on Automatic in Settings, BabaClips records the microphone Discord uses, and doesn't open a Bluetooth one that no other program uses. **Open log** says which it took.
- **No voice chat track audio:** per-app audio looks for one of the app's windows, so Discord may not be picked up while it's closed to the tray. Not verified; open its window once if this happens.
- **Discord or the game is missing with "Record all sound on this PC":** it plays on another sound device than Windows' default. Set it to the default one, or turn that switch off.
- **"Some of BabaClips' own files are missing":** install it again with `BabaClips-Setup.exe`. Clips and settings stay. **Open log** lists the files. If they go missing again, look at what the virus scanner removed.
- **Capture stopped with an error:** the clip window shows the reason at the top left. That game is skipped until you restart it. **Open log** shows why.
- **Windowed games** are recorded on a canvas the size of the monitor, scaled to fit.

## Testing graphics cards

**Test graphics cards** in the tray menu, when nothing is being captured, records a few seconds of the desktop with every graphics card and encoder in the PC. It takes 10 to 15 seconds for each, then opens a report in Notepad. The videos are deleted, and no sound is recorded. The report has the names and driver versions of the cards, the Windows version, the screen size, and what worked. It has no names, file names or pictures, so it's safe to send. It's kept as `%LOCALAPPDATA%\BabaClips\graphics-test.txt`. Starting a game stops the test.

## What has been tested

Tested on Linux, and with the Windows build and real OBS 33.0.3 files under Wine, using a synthetic video source and the CPU encoder: clips, full recordings, both at once, separate audio tracks (Linux), hotkeys, start and stop with a stand-in game, a full disk, and a hung engine.

Sharing was tested against a local S3-compatible server that checks signatures: upload, limits, error handling and the clip page. The rearranged web copy decodes identically to the original.

On a real PC (RTX 5080), League of Legends has been captured with NVENC and Windows Graphics Capture. The graphics card test there also recorded the desktop with AMF, on the AMD chip in the processor.

Sharing to real AWS works from that PC too. Trims were compared frame by frame with ffmpeg's decode of the original and matched exactly.

New sound levels were compared sample by sample with what the sliders should give, in Chromium and in the saved clips. The Windows build made the same file under Wine as on Linux.

Combined clips were compared frame by frame with the clips they're made of, and played in Chromium and Firefox, all with x264 recordings on Linux.

**Not tested yet:** combining clips recorded with NVENC, AMF or Quick Sync,  games on AMD graphics cards, anything on Intel ones, and laptops with two (only the choice between them, with stand-ins), the clip window's own title bar on a real PC, link previews in chat apps, other games, and long-term anti-cheat behaviour.

## Licence

GPL-2.0, see `LICENSE`, because OBS Studio and ObsKit.NET are. Whoever gets a build of BabaClips must be able to get its source too, so publishing a version puts its source beside it. The installer is made with [Inno Setup](https://jrsoftware.org/).
