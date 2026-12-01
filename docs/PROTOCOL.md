# PSN party and Share Screen protocol notes

These are my notes on how the PlayStation App (Android, version 26.11.1) handles parties, Share Screen and party voice chat. I put them together by watching what the official app sends and receives while using it normally, then confirmed most of it by getting CrossParty to work against the live service. Tokens, hashes and identifiers below are redacted or shortened. Anything I am not sure about is marked as such.

## The short version

Share Screen is ordinary WebRTC. The streaming console publishes to a mediasoup SFU hosted by Sony, and a viewer joins it as a receive-only peer using protoo signaling over a WebSocket. Video is H.264, audio is Opus. There is no device attestation anywhere in the flow (no Play Integrity, no SafetyNet, no integrity headers). The only credentials involved are the normal PSN OAuth access token and a short lived token handed out by the Share Screen backend.

The catch is that the details of an active broadcast are only delivered to devices that are members of the party, so a viewer has to create or join the party first and listen on the PSN push channel.

## Authentication

Login follows the same NPSSO to OAuth exchange that projects like psn-api and PSNAWP already document. One detail matters a lot: the access token has to be bound to a device id (`duid`). A token obtained without one works for the social APIs but gets a 401 from sessionManager and a 403 from the push service. A randomly generated duid in the format the mobile app uses is accepted, it does not need to belong to a real phone.

## Party sessions

Parties live in the sessionManager service at `https://m.np.playstation.com/api/sessionManager`.

Creating a party is a `POST /v2/partySessions` with the header `X-PSN-SESSION-MANAGER-SET-PROFANITY-FILTER-LANGUAGE-CODE` and a body shaped like this:

```json
{
  "v2PartySessions": [{
    "joinableUserType": "INVITE_ONLY",
    "visibilityType": "INVITE_ONLY",
    "maxMembers": 16,
    "sessionName": "",
    "sessionType": "ROOM",
    "members": [{
      "accountId": "me",
      "platform": "me",
      "customData4": "<opaque>",
      "pushContexts": [{ "contextId": "<random UUID chosen by the client>" }],
      "voiceChatActivated": false
    }]
  }]
}
```

Invites are sent with `POST /v2/partySessions/{id}/invitations` and the body `{"invitationType":"NORMAL","invitations":[{"to":{"accountId":"..."}}],"invitationsToGroups":[]}`. Leaving is `DELETE /v2/partySessions/{id}/members/me`.

Reading a party by id with a plain GET returns 405. The working way is `GET /v2/partySessions` with the session ids in the `X-PSN-SESSION-MANAGER-SESSION-IDS` header. The response lists members along with fields such as `platform`, `deviceUniqueId`, `voiceChatActivated` and `isOnShareScreen`, but it does not include `customData1`, which is where the broadcast details live.

## Push channel

Once the client is a party member, its push connection starts receiving party events, routed by account and by the `MOBILE_APP.PSAPP` application. The one that matters for Share Screen is `psn:sessionManager:sys:v2:ps:m:customData1:updated`. When a console starts sharing, it writes its broadcast details into its own member `customData1`, and this event is how the other members find out. The same channel also carries the voice chat signaling described further down.

## Share Screen viewer flow

The Share Screen backend lives at `https://bfe-prod.playstation-cloud.com`.

The viewer first calls `GET /v1/broadcast/sessionId`, which needs no authentication and returns `{"sessionId":"<viewer id>"}`. That id is used as the peer id for the rest of the session.

It then calls `POST /v3/broadcast/sessions/{viewerId}/authorize/view` with this body:

```json
{
  "broadcastInfo": {
    "hash": "<redacted>",
    "sessionID": "<broadcast id>",
    "sfuID": "<sfu host>-1",
    "signalingServerAddress": "<region>.signaling.brd.playstation-cloud.com",
    "signalingServerPort": "3443"
  },
  "npEnvironment": "np",
  "partySessionId": "<party id>",
  "platform": "MOBILE_APP",
  "sessionId": "<viewer id>",
  "userToken": "<PSN access token>"
}
```

`broadcastInfo` is exactly what the streamer published in `customData1`. The response is `{"sessionData":"<token>","handshakeKey":""}`, and `sessionData` becomes the `data` query parameter of the signaling WebSocket.

The app also posts telemetry to `POST /v1/events`. It is not needed for anything to work.

## Signaling

The WebSocket URL is `wss://<signalingServerAddress>:3443/?data=<sessionData>` and it has to be opened with `Sec-WebSocket-Protocol: protoo`. Every message is addressed to the SFU (`destination` set to `sfuID`) and carries `broadcastId` set to `"nativeStreamer-" + broadcastInfo.sessionID` and `peerId` set to the viewer id.

| Step | protoo method | Inner method | What happens |
|---|---|---|---|
| 1 | mediasoup-request | `getProfileInfo` | Returns the simulcast profiles, s0 (640x360) up to s3 (1920x1080), all at 30 fps |
| 2 | mediasoup-request | `createTransport` | Sends a receive-only offer with `kind:"audio_video"` and an initial profile; returns ICE and DTLS parameters |
| 3 | mediasoup-request | `createRemoteSDPChrome` | Sends the offer plus the transport parameters from step 2; returns the server SDP |
| 4 | mediasoup-notification | `updateTransport` | Sends the local SDP after applying the remote one; the server answers with a transport connected event |
| 5 | mediasoup-request | `enableConsumer` | Starts the media |

Note that step 4 is a notification, not a request. Server initiated notifications such as `consumerEffectiveProfileChanged` arrive with `request:true` and have to be acknowledged with `{"data":{},"id":<id>,"method":"mediasoup-notification","ok":true,"response":true}`.

## Media details

The server SDP offers H.264 at 90 kHz with packetization mode 1 (profiles 42e01f, 42001f and 4d001f) with RTX, and Opus for audio. Feedback includes NACK, PLI, FIR, REMB and transport-cc. The SFU is ice-lite with a single UDP host candidate, and uses DTLS-SRTP with rtcp-mux.

Three things tripped me up when building a receiver. The DTLS client certificate must be RSA, because an ECDSA certificate gets a handshake_failure alert from the SFU. The setup attribute in the remote SDP needs adjusting so that the viewer acts as the DTLS client. And the SFU picks the simulcast layer from the bandwidth the receiver reports, so a viewer that never sends REMB stays stuck at 360p. Sending a REMB of around 20 Mbps every second is enough to get the 1080p layer.

The SDP also advertises a Sony header extension, `sie:rtp-hdrext:rtp-payload-signature`. As far as I can tell nothing on the receive side depends on it.

## Party voice chat

Voice chat is mostly a direct WebRTC connection between party members, with the offers and answers exchanged as messages over the push channel. Before sending an offer the client has to mark its own member as `voiceChatActivated` in the party session, otherwise the console never answers.

Answers carry a sequence counter that increases on every renegotiation, so a client that only accepts the first one will drop later answers.

The official app opens a data channel named `control` on this connection and sends a periodic `hello` message over it. If that channel is missing, the PS5 closes the connection a fraction of a second after it comes up and sends a `bridge_fallback` message. In that case the members can move to Sony's relay, which the app calls rtcBridge and which behaves like a Jitsi Videobridge, but the direct connection works reliably once the `control` channel is in place.

Voice audio is Opus. The audio track is otherwise standard and no extra signing of RTP packets is required.
