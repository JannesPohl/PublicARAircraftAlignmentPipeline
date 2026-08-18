# AR Aircraft Alignment Pipeline

A Unity + AR Foundation app that runs a two-stage on-device CV model to
detect aircraft and their contrail heading, matching each detection
against live ADS-B traffic to provide a highly accurate real-world
heading. This enables accurate HUD-like overlays of aircraft positions
from live aircraft data against their real-world position.

The approach surpasses the accuracy of compass-based systems while being
streamlined specifically for the live-aircraft-position context, making
it a viable alternative to modern visual localization systems.

> This repository contains the Unity-side integration: CV inference,
> aircraft matching, and the AR alignment math. It does not include the
> full app (UI, or buildable project), it's shared to
> show the implementation of the pipeline itself. For the model training
> and data pipeline behind the CV models used here, see
> **[Aircraft Contrail Heading Detector](https://github.com/JannesPohl/PublicAircraftContrailHeadingDetector)**.

---

## The problem

AR Foundation's world tracking has no absolute reference to true north, a
session's _forward_ is arbitrary, set at startup. The combined SLAM
tracking and accelerometer, by contrast, provide a highly accurate _down_
measurement, translating to accurate pitch (°) readings without any
correction needed. This repo provides the missing yaw reference, using a
real, identifiable aircraft and its known live position as an absolute
bearing.

---

## Pipeline overview

```
     Camera frame
          │
          ▼
┌──────────────────────┐
│  Crop / rotate /     │  CameraImageCropper, CameraRayCalculator
│  downsample          │
└─────────┬────────────┘
          ▼
┌──────────────────────┐
│  Stage 1 — Detect    │  Sentis inference, heatmap peak-finding
└─────────┬────────────┘
          ▼
┌──────────────────────┐
│  Sustained-detection │  DetectionConfirmationTracker
│  confirmation        │
└─────────┬────────────┘
          ▼
┌──────────────────────┐
│  Stage 2 — Heading   │  Sentis inference, robust heading averaging
└─────────┬────────────┘
          ▼
┌──────────────────────┐
│  Pixel → world ray   │  CameraRayCalculator (device intrinsics)
└─────────┬────────────┘
          ▼
┌──────────────────────┐
│  Match against live  │  AlignmentMatcher, live OpenSky traffic
│  ADS-B traffic       │  (Plane, PlaneManager, PlaneFilter)
└─────────┬────────────┘
          ▼
┌─────────────────────┐
│  Yaw correction     │  smoothed rotation applied to the AR
│  applied            │  session's camera-offset transform
└─────────────────────┘
```

Both models training is documented in the linked training repo and run
on-device via Unity Sentis. This repo picks up from there.

---

## Detection: from camera frame to a confirmed peak

The current approach relies on user-guided initialization for efficient
aircraft searching. Identifying contrails across a full-frame camera
sensor image is costly: converting a full-resolution frame to a
CPU-accessible format costs considerably more than converting a smaller
region (e.g. 256×256px), and scanning an entire sensor's worth of pixels
would drastically increase the number of Stage 1 invocations needed. A
more automated approach remains possible and may follow in the future;
the current implementation instead detects aircraft only within a crop
region centered on the sensor, guiding the user to that region via an
overlay indicating its boundary and an enlarged live preview, so any
nearby visible contrail can be pointed at directly.

Camera pitch decides how the frame is cropped for Stage 1: a wide
256×256 crop, downsampled to the model's 128×128 input, above 60°, or a
native 128×128 crop below it, trading field of view for resolution
depending on how large the contrail is likely to appear. If the wide
crop finds nothing, a second attempt immediately retries with the
narrower, higher resolution crop.

Stage 1 is configured with a high threshold to lessen the chances of false-positive detections, to further strengthen accuracy a single detection isn't trusted on its own. Any detection opens
a short, fast-polling _confirmation window_, where each sample's peak count
feeds into a sliding-window tracker (`DetectionConfirmationTracker`),
which only calls a detection _confirmed_ once a required fraction of
recent samples agree on the same peak count, rejecting brief single-frame
false positives. Peaks near a crop's edge are individually
re-verified before being trusted, since false positives are more likely to occur here.

Once confirmed, Stage 2 produces a heading. Rather than relying on a
single frame, heading readings are accumulated across every sample
_during_ the confirmation window (`HeadingAccumulator`) and combined via
circular-mean outlier rejection before averaging, more robust than any
single reading, and a fallback for the rare case where the final
confirming frame itself doesn't yield a usable peak.

---

## From pixel to world-space ray

A detected pixel is only useful once it's a real 3D vector. This uses the
device's actual camera intrinsics (focal length, principal point) via AR
Foundation to perform a pinhole-camera unprojection, after first mapping
the pixel back through whatever crop and rotation was applied into raw
sensor space (`CameraRayCalculator`).

---

## Matching against live traffic

A world-space ray by itself doesn't say _which_ aircraft it is. Every
relevant plane currently tracked from OpenSky's live ADS-B feed, extended
through a simple linearly-interpolated position forecaster needed since
live data arrives with ~5-10s of delay
(`Plane`, `PlaneManager`, `PlaneFilter`), is a candidate. Matching narrows
to one of three altitude-dependent strategies (`AlignmentMatcher`), since
neither altitude nor heading matching is reliable across the entire sky:

| Detection elevation | Strategy                             | Why                                                                                                                              |
| ------------------- | ------------------------------------ | -------------------------------------------------------------------------------------------------------------------------------- |
| Near horizon        | Altitude-first, tight tolerance      | Live position data is available with an increased relative accuracy caused by range - range is guaranteed due to prior filtering |
| Mid-altitude        | Heading-filtered, altitude tie-break | Balances both signals                                                                                                            |
| Near overhead       | Heading-only                         | A small position error swings elevation angle wildly near zenith - apparent heading stays consistent                             |

Each candidate's _apparent_ heading, how its true 3D motion would look
projected onto the observer's view plane rather than its raw 3D heading
vector, is what's actually compared against the CV model's 2D output
(`SkyMath.ApparentHeading2D`).

A successful match's angular offset between the detection's ray and that
plane's live, extrapolated position becomes the yaw correction, smoothly
applied to the AR session's camera-offset transform.

---

## Fallback: gaze-based alignment

Passenger aircraft don't reliably produce contrails, and contrails are a
hard requirement for the detector above. Identifying the potentially
minuscule size and motion of an aircraft without a contrail through classical
motion filtering, computer vision, and tracking remains future work; the
current workaround is gaze-based alignment.

Before any CV match has succeeded, the pipeline still watches where the
user points the phone. We assume the user is tracking a nearby aircraft within the CV capture boundary, so close to the sensor center. If the camera holds inside a dynamically-computed
"steady" angular velocity threshold, derived from how fast nearby real
traffic could plausibly appear to move at the current pitch rather than a
fixed constant, for long enough, the sustained gaze is treated as a weak
signal that the user is tracking a real aircraft by eye, and the same
three-part altitude matching is attempted against it. A successful gaze
match still applies a real yaw correction but, unlike a CV match, never
fully locks alignment: it stops re-evaluating itself once locked in,
leaving the CV pipeline free to keep running and find its own, stronger
match later.

---

## What's not included

This repo is trimmed to the detection, matching, and alignment path and
its direct dependencies. Deliberately excluded:

- The full app UI and HUD.
- The live flight-schedule lookup (AeroDataBox) integration, only the
  plain data model it hands to other systems is included, not the API
  client.
- Anything Unity-project-specific needed to actually build and run this
  (scenes, prefabs, model weights, API credentials). This is source for
  reading, not a clone-and-run project.

---

## Repository structure

```
Alignment/                    # CV inference, confirmation, matching, yaw correction
├── AlignmentPipeline.cs          # full detection pass + state machine
├── AlignmentMatcher.cs           # 3-part candidate matching + yaw correction math
├── CameraImageCropper.cs         # crop / rotate / downsample / normalize → tensor
├── CameraRayCalculator.cs        # pixel → world-space ray, device intrinsics
├── CameraPreviewSampler.cs       # live preview of the model's actual input
├── SupportedCPUImageConfigSelector.cs
├── HeatmapPeakFinder.cs          # Stage 1 heatmap → peak detection
├── DetectionConfirmationTracker.cs  # sustained-detection confirmation window
├── HeadingAccumulator.cs         # robust heading averaging across a window
├── CVDetection.cs                # single-detection data struct
├── SkyMath.cs                    # elevation / apparent-heading / angular-speed math
├── AlignmentDebugState.cs        # debug/inspector snapshot data
├── AlignmentDebugDisplay.cs      # on-screen debug readout
└── SampledRegionOverlay.cs       # on-screen sampled-region box + detection overlay

OpenSky/                      # live ADS-B aircraft tracking
├── Plane.cs / PlaneManager.cs / PlaneFilter.cs / PlaneLocalState.cs
├── OpenSkyData.cs / OpenSkyResponseParser.cs
├── OpenSkyAuthenticator.cs / OpenSkyCredentialsLoader.cs / OpenSkyFetchScheduler.cs
├── NearestPlaneSelector.cs
└── LocalSpace/                   # geodetic → local AR-space conversion
    ├── LocalOrigin.cs
    ├── LocalPositionConverter.cs
    ├── LocalPositionHistory.cs
    └── LocalPositionReading.cs

Location/
└── LocationManager.cs          # device GPS, feeds OpenSky's bounding-box query

Shared/
├── GeoMath.cs                  # bounding boxes, haversine distance, local-tangent-plane conversion
└── GeoToUnityConverter.cs      # full WGS-84 ellipsoid geodetic → Unity-space conversion

AeroDataBox/
└── AeroDataBoxData.cs           # plain data model only (no API client)
```

---

## License

**All rights reserved.** Shared publicly for portfolio and reference
purposes, read it, draw inspiration from it, but no license is granted to
copy, modify, or reuse the code. Reach out if you'd like to discuss
anything beyond that.

---

## Related

- CV model training and data pipeline: **[Aircraft Contrail Heading Detector](https://github.com/JannesPohl/PublicAircraftContrailHeadingDetector)**
