# Offline AC-3 5.1 encoder prototype

This is the encoding step proposed in [issue #5](https://github.com/swiezaczek/vetro-audio-bridge/issues/5). It takes six discrete PCM channels and emits AC-3 syncframes. It sits outside the helper build and the Vetro package. Running the test makes no TV, network or audio-device calls.

## Run the round trip

Use an SDK with C# 10 and the .NET Core 3.1 targeting pack. The project follows the helper's major runtime roll-forward policy. Put FFmpeg on PATH or set `FFMPEG` to an executable path. The encoder has no FFmpeg dependency. Only the test uses it as an independent decoder.

```sh
dotnet run --project experiments/ac3-encoder/Ac3Check.csproj -c Release
```

[Verify.cs](Verify.cs) runs 80 frames at each bitrate. It checks bad input rejection, reuse of nonzero output buffers, both CRC regions, the decoded sample count, six distinguishable tones in channel order, overlap delay and silence. The final frames stress the bit budget with synthetic noise. The test only pipes data to and from FFmpeg.

## Encoder contract

- Create one [Ac3Encoder](Ac3Encoder.cs) per continuous stream. Choose 448 or 640 kbit/s explicitly. Each call consumes 1,536 normalized float samples per plane at 48 kHz, in FL, FR, FC, LFE, SL, SR order. Supply a band-limited LFE signal. The encoder cannot recover channels after a stereo downmix.
- Pass a caller-owned buffer of exactly `encoder.FrameBytes` to `EncodeInto`. It receives a single 32 ms AC-3 syncframe, 1,792 or 2,560 bytes respectively. There is no transport framing or output selection here.
- The analysis filter uses 256 samples of overlap (5.33 ms). Track timestamps and partial frames outside the encoder. Recreate it on discontinuities. At end of stream, account for the overlap and any zero padding when draining the final samples.
- This is a fixed-profile, lossy experiment. It uses long blocks and reuses exponents across a frame. Sharp attacks can exhibit pre-echo. No channel coupling, object metadata, receiver detection or automatic resampling is included.

## What remains for a playback trial

First confirm that the target setup plays a known 5.1 AC-3 track through the stock path. A test receiver must support the selected rate. Audio Bridge would need an opt-in way to get the six channels before downmixing and hand the resulting frames to a compressed output that the TV can actually use. Existing AC-3 playback and stereo fallback should stay available. Never feed compressed bytes into a PCM sink.

Neither an optical receiver lock nor speaker routing, A/V sync, seeking or track switches have been tested with this prototype. The separate S95C experiment that motivated it converted MKV audio before the stock player parsed the tracks. That setup used a single DLNA endpoint. This encoder has no dependency on that endpoint or any particular router.
