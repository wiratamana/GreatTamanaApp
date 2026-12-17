# Native Teams call client (no web view) - status and plan

Goal: join a Teams meeting without WebView2 (low memory), later with sound and video drawn / played by the app itself.
Code: `GTA.Tools.Impl\Src\Teams\Native\` (library) and `GTA.Teams.NativeProbe\` (headless test program). The web view version (`INFO.md`) stays as the working fallback.

## What works today (verified on 2026-12-16 against the real tenant, solo "Meet now" meetings)
Run `GTA.Teams.NativeProbe.exe [seconds]` (needs `Config\init.ini` with the Teams account next to it; the build copies it from the app build folder; session cache in `Credentials\`).
```
tokens ok (from the existing login, no new sign-in)
[trouter] web socket open -> connected -> registrar HTTP 202
[call] create meet-now HTTP 201 -> epconv HTTP 201 -> join HTTP 200 -> pushes: conversationUpdate x4, call/acceptance
... wait ...  [call] leave HTTP 204
```
* The call service **accepted a join from a client that is not the web client**, and answered our audio offer with a real media answer
  (media processor relay `52.115.x.x:3478` UDP + tcp-pass candidates, ICE ufrag/pwd, `a=setup:passive`, Opus 111, `x-ssrc-range`, `x-source-streamid`).
* Nothing is sent as media yet: the offer carries a RANDOM DTLS fingerprint and no ICE agent runs.
* Side effect of every test: a "GTA native probe (nobody invited)" meeting / chat thread appears in your Teams (nobody is invited or called).

## Code map
| File | Does |
|---|---|
| `TeamsNativeAuth.cs` | Tokens from `TeamsSession`: ic3 token (Trouter, registrar, call API), spaces token (create meeting), region, oid, tid, display name. |
| `TrouterClient.cs` | Trouter web socket (socket.io 0.9 framing): connect, `user.authenticate`, `trouter.connected`, registrar POST, `message_loss` ack, ping, push requests -> event + 200 answer. |
| `TeamsCallSignaling.cs` | `schedulingService/create` (Meet now), `epconv`, join POST (gzip JSON with the SDP offer), leave POST (plain JSON). |
| `TeamsNativeProbe.cs` | The whole flow + `BuildAudioOnlyOffer()` (Teams-flavour audio SDP). Logs `logs\native_probe_*.log` and `..._pushes.log` (pushes decoded from base64+gzip). |

## Protocol (from captures; see also INFO.md)
1. Token: ic3 `Authorization: Bearer` for everything on Trouter / registrar / `flightproxy`; spaces token only for `api/mt/{region}/beta/me/calendarEvents/privateMeeting/schedulingService/create`.
2. Trouter: `wss://go.trouter.teams.microsoft.com/v4/c?tc={"cv","ua","hr","v"}&timeout=40&epid={guid}&ccid=&dom=teams.cloud.microsoft&cor_id={guid}&con_num={ms}_0`, Origin `https://teams.cloud.microsoft`.
   Frames: `1::` connect; client `5:::{user.authenticate}`; server `5:1::{trouter.connected,args[0].url}`; pings `5:K+::{"name":"ping"}` -> `6:::K+["pong"]`;
   push `3:::{id,method,url,headers,body}` -> answer `3:::{id,status:200,headers,body:""}`. Push bodies = base64(gzip(JSON)).
3. Registrar: `POST https://teams.cloud.microsoft/registrar/prod/V2/registrations` `{clientDescription{appId:SkypeSpacesWeb,...},registrationId:<epid>,transports:{TROUTER:[{context:"",path:<trouter url>,ttl:3600}]}}` -> 202.
4. Callback URLs we hand to the call service: `{trouterUrl}callAgent/{agentGuid}/{8 hex}/{conversation|call}/{name}/` (rosterUpdate, conversationEnd, conversationUpdate, localParticipantUpdate, add*..., call/progress, mediaAnswer, acceptance, redirection, end, controlVideoStreaming, csrcInfo).
5. `POST https://api-{region}.flightproxy.teams.microsoft.com/api/v2/epconv` (gzip JSON `conversationRequest` + `groupChat.threadId` + `meetingInfo`) -> `conversationController`.
6. `POST <conversationController>` = join: same body + `meetingData{meetingCode,passcode}` + `callInvitation{callModalities,links,mediaContent{blob = SDP,contentType = application/sdp-ngc-1.0, mediaDescriptions, mediaLegId}}`.
   Headers: `MS-Teams-Partition/Region/Ring`, `X-MS-Migration: True`, `X-Microsoft-Skype-Chain-ID/Client/Message-ID`. Meet-now code and passcode come from `links.shortJoinUrl` (`/meet/{code}?p={passcode}`).
7. Server -> Trouter pushes: `conversation/conversationUpdate`, `conversation/rosterUpdate`, `call/acceptance` (contains `mediaContent.blob` = the SDP ANSWER and many control links), later `call/mediaRenegotiation`, `call/mediaAnswer`.
8. Renegotiation (seen with the web client): client POST `/cc/v1/negotiations/<id>` (answer), `/cc/v1/active/<id>` (new offer), `/cc/v1/mediaAnswers/<id>` (acknowledge).
9. Leave: `POST links.leave` plain JSON `{participants.from, conversationTransactionEnd{reason:noError,code:0,phrase:ConversationEndNoModalityConnected}, callTransactionEnd{code:0,subCode:0,phrase:CallEndReasonLocalUserInitiated,resultCategories:["Success"]}}` -> 204.
10. TURN credentials for the media relay: `GET https://teams.microsoft.com/trap/tokens` (ic3 token) -> `{tokens:[{realm:"rtcmedia",username,password}],expires:604800}` (not used yet).

## Plan - what is still missing (in this order, each step testable with the probe)
1. **Join an existing meeting by its link** (not only Meet now): resolve `meetup-join` link / calendar event -> threadId, organizer oid, tenant, meetingCode/passcode. Needs one more capture (the web client resolves a join link before the first epconv).
2. **ICE + TURN + DTLS-SRTP** (the big step): real offer from a WebRTC stack (candidate: `SIPSorcery` - newer than 8.0.14, that version has known advisories - with BouncyCastle DTLS), real DTLS fingerprint, TURN allocate on the relay with the `trap/tokens` credentials, DTLS as client (`setup:passive` on the server), SRTP cipher as the server picks (web client got `SRTP_AEAD_AES_256_GCM`).
   Proof of step: `connectionState=connected`, server pushes roster with us as connected, RTP packets arrive.
3. **Convert the SDP both ways** (Teams flavour: `RTP/SAVP`, `x-ssrc-range`, backslash extmap URLs, `a=label`, `x-signaling-fb`) so a normal WebRTC stack accepts the server answer.
4. **Audio**: Opus decode/encode (e.g. Concentus, managed) -> Windows audio out / in (e.g. NAudio / WASAPI). The Teams `main-channel` data channel and RTCP `x-message` are needed for dominant speaker etc., not for basic sound.
5. **Video receive**: the server answer has `recvonly` slots; screen share arrived as AV1 1080p. Needs an AV1 decoder (dav1d, native) or an offer without AV1 so the server uses H.264 (decoder: Windows Media Foundation or ffmpeg). Frames go to an Avalonia `WriteableBitmap`.
6. Keep-alive, renegotiation (`call/mediaRenegotiation` push -> answer), roster, mute/unmute, leave on window close.
7. Memory/CPU measurement against the web view version, then decide which one is the default.

## Honest risks
* Undocumented private protocol of the Teams web client. Microsoft changes it without notice (`TsCallingVersion` is in every request). Expect repairs after Teams updates.
* Check company policy: the client presents itself with the Teams web app's client id and user agent.
* Step 2 is the real work: nothing in this folder moves a single media packet yet.
* Never log tokens. The probe logs contain the meeting code, passcode and ICE credentials of throw-away meetings: local only.


## Findings 2026-12-16 (second round) - read before building the "real" join
* **The call acknowledgement is the Trouter ANSWER to the `call/acceptance` push** (JSON body `{"callAcceptanceAcknowledgement":{"links":{mediaRenegotiation, transfer, replacement, balanceUpdate, retargetCompletion, controlVideoStreaming, updateMediaDescriptions}}}`
  with fresh callback urls). Without it the call service ends the call after ~30 s: `call/end` code 408 / subCode 10056 "Call Controller timed out while waiting for acknowledgement".
  Implemented in `TeamsCallSignaling.RespondToPush` + `TrouterClient.PushResponder`. With it the call leg stayed up for at least 90 s without any media.
* **Join from the link only works**: `NativeMeeting.FromJoinLink()` takes thread id + organizer (`Oid`) + tenant (`Tid`) from the normal join link; `meetingData` (code / passcode) is not needed. So calendar events can be joined natively.
* **A call leg without media is INVISIBLE**: a web client that joined the same meeting saw 0 participants (`preheatedParticipants: 1` = itself) and no `rosterUpdate` pushes. The native leg does not appear in the roster, so other people neither see nor hear it.
* **Side effect**: the join sets `isMeetingActivated = true` (the meeting is "started"). Doing that in somebody else's meeting, for no benefit, is wrong. So the app does NOT join the call natively in real meetings until media works. The probe (`GTA.Teams.NativeProbe`) is the only place that joins, and only meetings it creates itself.
* Display-name suffix (`DisplayNameSuffix`, e.g. " [GTA text-only]") is sent in `participants.from.displayName`; it was never visible anywhere (nobody sees the leg), so it is unverified.
* Roster over HTTP: `links.getAllParticipants` / `searchParticipants` answer 405 for GET (probably POST with a body) - not explored.

## What the two buttons do (calendar event card)
* **Join with web view** - the real meeting: sound, camera, screen share in the embedded Teams web client (`MeetingWindow`, about 1 GB of memory).
* **Join without web view** - `NativeMeetingWindow`: NO web view, very low memory, **text only**. It does NOT join the call (see above). It follows and answers the meeting chat (same chat service as the Chats tab,
  thread id from the join link, polled every 5 s) and has a one-click "Open meeting with web view". A yellow banner says plainly: no sound, no video, you are not in the call.
  Disabled when the event has no `meetup-join` link. Command line test: `--join-meeting "chat:<join link>"`.
* When the native media stack exists (steps 2-5 above), this button becomes the real no-web-view join.
