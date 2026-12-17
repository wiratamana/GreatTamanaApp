# Teams meeting in the app (embedded web client) – INFO

Status: working for sign-in, join page, audio devices. Video with other people is **not tested yet** (needs a real meeting).
Everything here lives in `GTA.App.Teams` (plug-in). The only change in `GTA.App` is the app manifest (see "Manifest").

## What the user sees
1. Calendar -> click an event -> **Join meeting** (only shown when the event has a join link and is not cancelled).
2. A **meeting window** opens. It runs the Teams web client inside WebView2 (Edge engine). Nothing goes to the browser or the Teams desktop app.
3. First time only: the window signs in by itself with the account the app already uses for Teams chat (`AccountKind.Teams`).
4. You land on the Teams pre-join screen. Click "Join now" yourself (the app never clicks it).
5. Top bar of the meeting window: `Log` box, `Logs` button, `Reload`, `Other join page`, `Leave`.

## Files (all in this folder)
| File | Purpose |
|---|---|
| `WebView2Host.cs` | Avalonia has no web view. This makes a native child window (HWND) and lets WebView2 draw into it. |
| `MeetingWindow.cs` | The window: bar, navigation, permissions, events. |
| `MeetingWindow.SignIn.cs` | Auto sign-in (see below). |
| `MeetingWindow.Diagnostics.cs` | Meeting logs + report (see below). |
| `MeetingAutoJoin.cs` | Command line shortcut (see below). |
| `../Calendar/EventDetailsWindow.cs` | The Join / Copy link buttons. |

Other changed files: `TeamsCalendarModels.cs` (`JoinUrl`, `IsOnlineMeeting`, ...), `TeamsSessionClient.Calendar.cs` (asks Graph for `onlineMeeting`),
`Tools.Teams.FetchCalendar.cs` (tool output now ends with `| join <url>`), `CalendarModels.cs` (tooltip), `GTA.App.Teams.csproj` (WebView2 package + DLL copy), `GTA.App/app.manifest`.

## Command line (hidden features, no UI)
```
GTA.App.exe --join-meeting "2026-12-14 11:00"      my calendar, event that starts at that time (PC time zone)
GTA.App.exe --join-meeting "11:00"                 today
GTA.App.exe --join-meeting "https://teams.microsoft.com/l/meetup-join/..."
GTA.App.exe --join-meeting teams-home              opens the Teams web client itself (test helper, e.g. for "Meet now")
GTA.App.exe --meeting-net-log                      force diagnostics ON for this start
GTA.App.exe --meeting-debug                        screenshot + page text every 6 s into logs\meeting_debug\, and remote control (see below)
GTA.App.exe --meeting-browser-args "<switches>"    extra Chromium switches (memory experiments)
```
Remote control (only with `--meeting-debug`, **not in the co-worker build**): write one line into `logs\meeting_cmd.txt`:
`js <script>`, `click <x> <y>`, or `shot`. The answer appears in `logs\meeting_cmd_result.txt`. It was used to drive "Meet now" tests.

## Sign-in (MeetingWindow.SignIn.cs)
The web view has its own cookies, so the app's chat login is not shared. Without sign-in you join as a **guest** ("Type your name").
* First meeting: open `teams.microsoft.com/v2/`, fill `login.microsoftonline.com` with the saved Teams account, answer "Stay signed in", wait until Teams is open, then open the meeting.
* Cookies stay in `%LOCALAPPDATA%\GreatTamanaApp\Teams\WebView2`. `signed_in.flag` there means "skip sign-in next time".
  If the guest page ever shows up again, the flag is deleted and sign-in runs once.
* Safety: password is typed only on host `login.microsoftonline.com`; max 2 password and 4 e-mail submits (no lock-out loop); after that you can type by hand; nothing secret in logs.
* Works for a managed domain with password only (no MFA) – what this tenant does today. MFA / conditional access = sign in by hand once in the window.

## Diagnostics – logs for later analysis
Default **ON** (box `Log` in the bar; change applies from the next meeting; stored as `diagnostics_off.flag` in the WebView2 folder).
Each meeting writes `logs\meeting\<yyyyMMdd_HHmmss>\` next to `GTA.App.exe` (20 newest are kept):

| File | Content |
|---|---|
| **`report.txt`** | **Read first.** Rewritten every 10 s. Verdict (inbound/outbound video?), connections, offers/answers/renegotiations, selected ICE pair (UDP / relay), SRTP cipher, bytes per audio/video, resolution, fps, lost packets, codecs, camera/screen requests, tracks, data channels, call API calls, Trouter event names. |
| `net.log` | Every request (host + path, **no query**), web socket frames (first 400 chars), WebRTC events (SDP summary, ICE state), statistics every 10 s. |
| `signal.log` | Full bodies of the Teams call API (`flightproxy ... /epconv`, `/conv/...`). Gzip is decoded. Contains the SDP offer. |

Removed from the logs: JWT tokens, cookies, meeting code, passcode, ICE ufrag/pwd, DTLS fingerprints. Still in there: your user id, display name, tenant id, your public IP (ICE candidates), thread ids.
**Treat the folder as internal. Do not post it publicly.**

How to ask for analysis: after a meeting with video, give the newest folder (at least `report.txt`) to the assistant.
Things to look at: `in video` lines (resolution, fps, `decoder=`), codec (H264 / AV1), `renegotiations`, `data channels`, `Trouter event names`, `x-` lines of the last offer in `signal.log`.

## Manifest (GTA.App/app.manifest)
Without a "supported OS" list Windows runs the exe in Windows 7 mode and Avalonia cannot create the native child window for WebView2:
`Unable to create child window for native control host. Application manifest with supported OS list might be required.`
GTA.App must be **rebuilt** (not only the plug-in) to get it.

## Deployment
* `GTA.App.Teams.csproj` copies `GTA.App.Teams.dll`, `Microsoft.Web.WebView2.Core.dll` and `WebView2Loader.dll` (x64) next to `GTA.App.exe`. All three must be there.
* Needs the **WebView2 Runtime** on the PC (comes with Edge / Windows 11). Missing = the window shows a clear message.
* Co-worker build: compiles. The remote control (`--meeting-debug`) is compiled out with `#if !CO_WORKER_USE`.
  Sign-in and diagnostics are still in. Decide if you want diagnostics off there.

## Memory (measured at the pre-join page, before any call)
About **980 MB** private memory over 9 processes; the Teams page renderer alone is about 610 MB (Teams' JavaScript – the same in Edge).
`--meeting-browser-args "--disable-features=IsolateOrigins,site-per-process --renderer-process-limit=1 --disable-background-networking --disable-extensions --disable-component-update --js-flags=--max-lazy"`
gave about 850 MB (-130 MB). It lowers browser security (no site isolation), so it is **not** the default. Not tested in a live call.
Memory during a call is not measured yet.

## Known issues / limits
* Not tested with other people or video (a solo meeting never receives video, and Teams sends no video when nobody asks – see below).
* The join page `teams.microsoft.com/v2/?meetingjoin=true#/l/meetup-join/...` is from experiment, not from a spec. `Other join page` uses the original link.
* Teams is moving to `teams.cloud.microsoft`. Both hosts are handled (permissions + sign-in). A layout change by Microsoft can break the auto sign-in script; the `[MEETING]` lines in the session log show where.
* Camera/microphone permission is auto-allowed only for Microsoft hosts (`*.microsoft.com`, `*.cloud.microsoft`, `*.live.com`, `*.office.com`, `*.skype.com`, `*.microsoftonline.com`).
* Chromium may show a native bubble ("manage windows on all displays") when you share a screen. It is not part of the page.
* Only one meeting window at a time.

## Research result: a "headless" client without WebView (NOT built)
Findings from the captured traffic (real solo "Meet now" calls):
* **Media** = WebRTC. TURN relay `gateway-world.az.relay.teams.cloud.microsoft` (UDP 3478, TCP 443, TLS 443). DTLS-SRTP `SRTP_AEAD_AES_256_GCM`.
  Audio Opus 48 kHz stereo (+ RED, G.722, PCMU/PCMA). Video H.264 (several profiles) and AV1, with RTX. The offer has 1 audio + 18/19 video sections in one bundle, plus a data channel `main-channel`.
  There is no URL to read frames from. Keys exist only at the two ends, so a headless client is a second full Teams client.
* **Call setup** = HTTPS to `api-<region>.flightproxy.teams.microsoft.com/api/v2/epconv`, then `POST` to the returned `conversationController`
  (`/conv/<id>`, gzip JSON `conversationRequest`). Token: Entra access token `aud=https://ic3.teams.office.com`, `scp=Teams.AccessAsUser.All`, app `5e3ce6c0-2b1f-4285-8d4b-75ee78787346` (the Teams web app).
  The body holds ~10 callback URLs on Trouter and the SDP in `mediaContent.blob` in a **Teams-modified SDP** (`RTP/SAVP`, `a=x-signaling-fb`, `a=x-ssrc-range`, `a=label:main-audio`, backslash extmap URLs).
  The answer comes later through the **Trouter** websocket (`wss://go.trouter.teams.microsoft.com/v4/c`, first message `user.authenticate`). Teams JS converts the SDP in both directions.
* **Video is on demand.** `a=x-signaling-fb: x-message app send:src recv:src,vc`. Even with screen sharing on, a solo meeting sent **0 video bytes**
  (no renegotiation, no `controlVideoStreaming`). Video flows only after another participant asks for it.
* What a native client would need: Trouter client + registration, call-control JSON, SDP translation both ways, a .NET WebRTC stack (ICE/TURN/DTLS-SRTP),
  Opus + H.264 decoders, and the proprietary video-request messages. Weeks of work, breaks whenever Teams updates (`TsCallingVersion` is in every request),
  and uses the web client's private protocol – check company policy first.
* Next step if ever wanted: capture a call with a **second participant who sends video** (second account or another device) and read `report.txt` + `signal.log`
  to see the `x-message` video requests and the real renegotiation. Only then decide.

## Test recipe (no other people needed)
`GTA.App.exe --join-meeting teams-home --meeting-debug` -> Calendar -> "Meet now" in the calendar toolbar (**not** the button inside a chat: that calls the chat members) -> Start meeting -> Join now.

## Live capture 2026-12-16 (35 min meeting with a shared screen) - first real video data
Folder: `publish\logs\meeting\20261216_093027`.
* Inbound video **works** in the embedded client: 1 stream AV1 1920x1080, 3-5 fps (screen share), 86 MB in 35 min = avg **332 kbps**, peak 822 kbps,
  283 packets lost of ~108,000 (0.26 %). One small H.264 320x180 stream appeared later (3.7 KB). Outbound video: none seen. Audio in 8.0 MB, out 0.18 MB.
* **Decoder: `dav1d (fallback from: ExternalDecoder (D3D11VideoDecoder))`** = AV1 is decoded in SOFTWARE on this PC (no hardware AV1 decode).
  1080p AV1 on the CPU is a likely reason for CPU/memory load.
  Idea (not tested): make the browser not offer AV1, so Teams picks H.264, which has D3D11 hardware decode. Try with a Chromium switch via `--meeting-browser-args`.
* Join sequence (times from signal.log):
  09:31:07 `epconv` -> 09:31:13 POST `/conv/<id>` (offer, modalities `Audio` + `ScreenViewer`, 13 media sections = 1 audio + 12 video, every section has `a=x-ssrc-range`,
  content type `application/sdp-ngc-1.0`) -> 09:31:14 Trouter push `call/acceptance` -> 09:31:19 push `call/mediaRenegotiation`
  -> client POST `/cc/v1/negotiations/<id>` (answer, 7 recvonly video slots: mid 2,3,5,6,7,8,9; `sendSideBWSeed` 600000 bit/s)
  -> 09:31:20 client POST `/cc/v1/active/<id>` (renegotiate, new 29 KB offer) -> push `call/mediaAnswer` -> client POST `/cc/v1/mediaAnswers/<id>` (acknowledge)
  -> 09:31:25 answer again (seed 1,333,368 bit/s) -> **09:31:29 first video bytes** (about 16 s after the join POST).
* Trouter pushes are HTTP-like frames `{"id":N,"method":"POST","url":"/v4/f/<id>/callAgent/.../<name>/"}`; the client answers each with `{"id":N,"status":200,...}`.
  Names seen in 35 min: `conversation/rosterUpdate` x65, `call/mediaRenegotiation` x2, `call/mediaAcknowledgement` x2, `call/acceptance`,
  `conversation/conversationUpdate`, `call/mediaAnswer`, `call/end`. Nothing else.
* **No `controlVideoStreaming` push and no extra request was needed** to receive the screen share: the video came from the negotiation alone
  (ScreenViewer modality + recvonly slots). Camera video of other people was not in this meeting, so the `x-message` request path is still unseen.
* Data channel `main-channel`: about 4,000 messages / 226 KB in 35 min (~56 bytes each, roughly every 0.5 s). Content is not logged.
* ICE: UDP to relay `52.112.185.88:3478`, RTT 62 ms, SRTP_AEAD_AES_256_GCM. 3 peer connections were created, 2 offers / 2 answers.
* Effect on the headless idea: the receive path for a shared screen is simpler than feared, but everything else is unchanged (Trouter client, `sdp-ngc` SDP,
  WebRTC stack, AV1 decoder (dav1d, native) or forcing H.264). Still weeks of work and policy risk. Not started.

## UPDATE 2026-12-16: native client started (no web view)
The headless client reaches the point where Teams **accepts the join and answers the media offer** (Trouter + registrar + create meeting + epconv + join + leave all work).
No media yet. Status, protocol, code map and plan: see `NATIVE.md`. Test program: `GTA.Teams.NativeProbe`.

## UPDATE 2026-12-16 (later): two join buttons
The calendar event card has **Join with web view** (this document) and **Join without web view** (text-only meeting chat window, no call; see `NATIVE.md`, section "What the two buttons do").
