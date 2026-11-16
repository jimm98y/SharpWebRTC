# Design: two-way media and renegotiation

Status: all six steps done (2026-11-16). Data channels are out of scope.

The browser check (step 6) is `src/SharpWebRTC.BrowserCheck`. It passes all four scenarios on
Edge 157, Chrome and Firefox 160, run headless:

1. Two videos with the same payload type are told apart.
2. A track C# adds mid-call is decoded by the browser.
3. A video the browser stops is stopped on the C# side.
4. Under glare, both new tracks get negotiated.

It found one library bug that the loopback tests could not: Firefox offers every m-line after the
first of each media type as `a=bundle-only` with port 0 (its default `balanced` bundle policy).
SharpWebRTC rejected those as if port 0 meant rejected. It now accepts them as part of the bundle.

Where the implementation differs from the design below:

- **Concurrent calls throw rather than queue.** A second `CreateOfferAsync`, `CreateAnswerAsync`
  or `SetAnswer` started while one is running throws `InvalidOperationException`.
- **No offerer-side ICE restart yet.** `OfferOptions { IceRestart = true }` is not built. The
  answerer still restarts ICE when the peer's offer has new credentials.
- **Re-offers use the negotiated formats.** A track that was already negotiated re-offers the
  formats agreed for it, so a codec dropped in an earlier answer is not offered again.
- **`NegotiationNeeded` is raised on explicit changes only:** `AddTrack`, setting `Direction`, and
  `Stop()`. It is also raised after an answer that left a local track without an m-line. It is
  never raised before the first offer or answer.
- **Rejected tracks are stopped.** A track the answer rejects is stopped for good (`IsStopped`), as
  JSEP treats a port-0 m-line.
- **`TrackAdded` comes after the call returns.** It is raised after the negotiation call has
  released its guard, so a handler can offer straight away.
- **Rolling back the first offer closes the ICE agent.** That offer created the agent with the
  controlling role, which is fixed when it is created. The next offer or answer creates a new one
  with the right role.
- **Perfect negotiation needs ordered signalling.** The polite side's answer must reach the peer
  before the offer it makes right after. If they are reordered, the impolite side ignores that
  offer too and both sides wait forever. `TestGlare` hit this with an unordered test harness.

## Where it is today

- One role per connection, fixed by the first call. `CreateAnswerAsync` makes a receiver: every
  accepted m-line is answered `recvonly`. `AddTrack` + `CreateOfferAsync` makes a sender: every
  m-line is offered `sendonly`. `_isOfferer` blocks the other half.
- `MediaTrack` mixes two things: an m-line (mid, formats) and a direction, which it infers from
  whether there is an `RtpSender` (`IsSending => Sender != null`).
- A later offer is accepted only if its media match the first exactly
  ([PeerConnection.cs:436](../src/SharpWebRTC/PeerConnection.cs#L436)). In practice that limits it
  to an ICE restart. The offerer can't offer again
  ([PeerConnection.cs:605](../src/SharpWebRTC/PeerConnection.cs#L605)).
- Incoming RTP is routed to a track by payload type alone
  ([PeerConnection.cs:910](../src/SharpWebRTC/PeerConnection.cs#L910)). This already breaks when a
  browser offers two video m-lines: Chrome gives both the same payload types and tells them apart
  by SSRC and the MID header extension.

## Goals

1. Either side can send, receive, or both, on any m-line.
2. Either side can make a new offer once the first exchange is done: add an m-line, stop one,
   change a direction, or change formats. ICE and DTLS stay as they are.
3. Glare (both sides offering at once) can be resolved with "perfect negotiation": the polite side
   rolls back its own offer.
4. Packets reach the right m-line when payload types are shared across m-lines.

Not goals: a new DTLS association during renegotiation (new fingerprint or role flip), un-bundling,
recycling the mids of stopped m-lines in our own offers (we will accept a peer that recycles
them), and simulcast.

## Model

### `MediaTrack` becomes a transceiver

It keeps its name, so existing callers still compile. It stands for one m-line, both ways:

```cs
public enum MediaDirection { SendRecv, SendOnly, RecvOnly, Inactive }

public sealed class MediaTrack
{
    public string Kind { get; }
    public string Mid { get; }                          // null until negotiated, for one added
    public IReadOnlyList<RtpFormat> Formats { get; }    // the negotiated formats

    public MediaDirection Direction { get; set; }       // what this side wants; setting it raises NegotiationNeeded
    public MediaDirection? CurrentDirection { get; }    // what was last negotiated; null before
    public bool IsStopped { get; }                      // its port is 0: rejected or stopped
    public bool IsRejected { get; }                     // kept: stopped by the peer's answer

    public bool IsSending  => CurrentDirection is SendRecv or SendOnly && !IsStopped;
    public bool IsReceiving => CurrentDirection is SendRecv or RecvOnly && !IsStopped;

    public uint LocalSsrc { get; }                      // allocated when it is created, kept for its life
    public IReadOnlyList<uint> Ssrcs { get; }           // remote sources seen, as now
    public void Stop();                                 // port 0 in the next offer; it can't be restarted
}
```

Every track gets an `RtpSender`, so a track the peer created can start sending later. `IsSending`
changes meaning from "was added locally" to "is negotiated to send", which is what callers
actually check.

### Signalling state

```cs
public enum SignalingState { Stable, HaveLocalOffer, HaveRemoteOffer, Closed }
public SignalingState SignalingState { get; }
public event EventHandler NegotiationNeeded;
public event EventHandler<MediaTrack> TrackAdded;       // an m-line now receives (like ontrack)
```

We keep the combined API, because callers already use it and it rules out the half-applied states
that browsers allow:

| Call                   | Allowed in       | Effect                                                                   |
|------------------------|------------------|--------------------------------------------------------------------------|
| `CreateOfferAsync()`   | `Stable`         | Offer from all tracks; first time creates the ICE agent → `HaveLocalOffer` |
| `SetAnswer(answer)`    | `HaveLocalOffer` | Applies the answer → `Stable`                                            |
| `CreateAnswerAsync(o)` | `Stable`         | Applies the offer and returns the answer; stays `Stable`                 |
| `Rollback()`           | `HaveLocalOffer` | Discards the pending offer; tracks go back to their last negotiated state |

`CreateAnswerAsync` in `HaveLocalOffer` throws `InvalidOperationException`, which signals glare.
The polite side calls `Rollback()` and then answers; the impolite side ignores the peer's offer.
`HaveRemoteOffer` exists only for state reporting, during the `await` while candidates gather on
the first answer.

`_isOfferer` stays, but only to fix the ICE role and the DTLS role of the first exchange.

## Negotiation rules

### Offers (first and later)

- One m-line per track, in creation order. A new track is appended with a fresh mid, and the
  BUNDLE group lists every m-line that isn't stopped.
- `a=` direction comes from `Direction`. A stopped track is port 0, direction `inactive`, and has
  no ICE or DTLS lines.
- A sending m-line has `a=msid`, `a=ssrc ... cname`, and `a=ssrc ... msid`, as now.
- `a=setup:actpass` in every offer. An answer to a later offer must keep the existing DTLS role.
  If it flips the role, or its fingerprint differs, we throw `NotSupportedException`, as we do
  today for a new fingerprint.
- ICE credentials stay the same unless an ICE restart is asked for
  (`CreateOfferAsync(new OfferOptions { IceRestart = true })`). The answerer already supports this.

### Answers (first and later)

For each offered m-line, find its track:

1. By mid, if a track already has it.
2. Otherwise, a local track of the same kind with no mid yet and not stopped. This is how an app
   that called `AddTrack` before answering gets to send.
3. Otherwise, a new track with direction `RecvOnly`, if the peer sends and `AcceptFormat` accepts
   one of its formats.
4. Otherwise, rejected (port 0), as now.

The answered direction is the local `Direction` intersected with the offered direction, reversed.
For example, a `SendRecv` offer and a `RecvOnly` local track answer `recvonly`, and a `SendOnly`
offer and a `SendRecv` local track answer `recvonly`. Formats are the intersection, using the
offerer's payload types (JSEP 5.3.1).

An answer to an m-line that sends must offer feedback on its formats as well. Today it includes
only `nack pli`, because it never sends
([PeerConnection.cs:532](../src/SharpWebRTC/PeerConnection.cs#L532)). A sending m-line echoes
whatever the offer has of `nack`, `nack pli`, `ccm fir`.

### What a later description may change

Allowed: new m-lines; direction; stopping; formats of an existing m-line; ICE credentials.

Refused with `NotSupportedException` and no state change: a different fingerprint, a DTLS role
flip, a changed kind or reordered m-lines, and leaving BUNDLE.

Everything is validated against a copy of the track state and committed only if it all passes, so
a refused description leaves the connection as it was. `Rollback` reuses the same snapshot.

## Demultiplexing (RFC 9143 9.2)

The payload-type table is replaced by a `Demux` snapshot built from each new pair of descriptions
and swapped in with a single reference write. The receive path never takes `_sync` to route a
packet. Per packet:

1. SSRC already bound to a track → that track.
2. MID header extension (`urn:ietf:params:rtp-hdrext:sdes:mid`), if negotiated → that track, and
   the SSRC is bound.
3. `a=ssrc` lines of the remote description → that track, and the SSRC is bound.
4. A payload type unique to one receiving m-line in the BUNDLE group → that track, and the SSRC is
   bound.
5. Otherwise, dropped.

This needs a minimal `a=extmap`: offer and accept the MID extension alone, and parse the RFC 8285
one-byte and two-byte header extensions on receive. We don't need to send it, because our offers
and answers always signal `a=ssrc`. The other extensions remain step 4 of the roadmap.

`RtpPacketEventArgs.Offset` stays 0. The payload offset now accounts for CSRCs and extensions,
which callers already have to handle.

## Threading

- `CreateOfferAsync`, `CreateAnswerAsync`, `SetAnswer` and `Rollback` take a negotiation lock, so
  only one runs at a time. Calls from two threads queue; they don't interleave.
- Track state changes are committed under `_sync`. `SendRtp` reads `IsSending` and `Formats`
  without a lock, so these become fields that are swapped as one reference (an immutable
  `NegotiatedState` per track).
- `NegotiationNeeded` is raised once per change, after the call that caused it returns and only in
  `Stable`. It is raised again after `SetAnswer` if changes queued up while an offer was pending.

## Public API changes

Additions: `MediaDirection`, `SignalingState`, `OfferOptions`, `MediaTrack.Direction`,
`CurrentDirection`, `IsStopped`, `IsReceiving`, `Stop()`, `PeerConnection.SignalingState`,
`Rollback()`, `NegotiationNeeded`, `TrackAdded`, and `AddTrack(kind, direction, formats)`.

Behaviour changes, which are allowed because nothing has been released:

- `AddTrack` works after the first exchange and raises `NegotiationNeeded`.
- `IsSending` means "negotiated to send".
- `SendRtp` on a track not negotiated to send returns `false`. Today it throws `ArgumentException`
  for a track that receives.
- `CreateOfferAsync` and `SetAnswer` are callable on a connection that answered, and
  `CreateAnswerAsync` on one that offered.

## Implementation steps

Each step builds, passes the existing tests, and adds its own.

1. **Refactor, no behaviour change.** Add `MediaDirection` and the track fields. Merge
   `CreateOffer` and `CreateAnswer` into one m-line writer driven by track state. Merge
   `AnswerAgain` into the general answer path behind the "same media" check that exists today.
2. **Demux.** Build the `Demux` snapshot; parse the MID extension; negotiate its `extmap`.
   Test: two video m-lines with the same payload type, told apart by SSRC and by MID.
3. **Two-way, first exchange.** Directions in `AddTrack`; the answerer associates local tracks and
   can answer `sendrecv`; the offerer receives. Test: two `PeerConnection`s, `sendrecv` audio and
   video, packets and reports both ways.
4. **Renegotiation.** Either side offers again; new, stopped and redirected m-lines;
   `NegotiationNeeded` and `TrackAdded`; refused descriptions leave state untouched. Tests: add
   video mid-call, stop it, flip `sendonly` to `sendrecv`, re-offer from the side that answered
   first.
5. **Rollback and glare.** Test: both sides offer at once; the polite side rolls back and answers.
6. **Browser check.** Chrome and Firefox offering `sendrecv` with two video m-lines; adding a track
   mid-call from the browser side and from ours.

## Open decisions

- Should `AddTrack` default to `SendOnly` (today's behaviour) or `SendRecv` (the browser's)? The
  proposal is `SendOnly`, to keep current callers unchanged, with the direction overload for the
  rest.
- Combined `CreateAnswerAsync(offer)` versus split `SetRemoteDescription` / `CreateAnswer`. The
  proposal keeps it combined. Splitting it later is purely additive.
