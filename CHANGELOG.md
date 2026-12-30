# Touch 'N' Stars

## 2.0.0.0
- fix(phd2): the PHD2 functions use the address and port of the profile. Before, they always used port 4400 plus instance number minus 1, so a stop could reach the wrong PHD2
- fix(v3): the status line is empty again after a slew, parking or homing was stopped
- New contract `/api/v3`, profile: the folders of the sequencer have to exist (`profile.folderNotFound`)
- fix(sequence): gain and offset -1 (default of the camera) are no longer reported as an error
- Reloading `/overview`, `/rig`, `/start`, `/pins` and `/polar-alignment` opens the app instead of a 404, and Ukrainian is accepted as language
- New contract `/api/v3`, USB drives: copy all new images or a selection to a stick and eject it, also on a Raspberry Pi without a desktop
- New contract `/api/v3`, files: copy and move between folders, and quick thumbnails of FITS and XISF files
- New contract `/api/v3`, camera: capture with saving, plate solving and a picture for the app, abort, cooling and warming over a time, settings, and the guide camera on PINS. A client's capture never ends the exposure of a sequence. Based on the ninaAPI v3 by Christian Palm (@christian-photo)
- New contract `/api/v3`, images: list of the night, pictures and thumbnails in the size the app needs, renaming and deleting
- New contract `/api/v3`, profile and application: read, switch, clone and remove profiles and set single values without losing one that N.I.N.A. has not saved yet, the horizon, plugins and the events of the night. API keys are never sent
- New contract `/api/v3`, flat panel, flats and guider: every command is a job the app can follow and cancel, also after it was closed and opened again; canceling the start of guiding really stops PHD2
- New contract `/api/v3`, mount and sequence: slew, center and rotate, park, unpark and home are jobs that tell how they ended; one stop ends every movement and answers when the mount really stands, also when it is sent by another client or by canceling the job. Starting a sequence answers when it runs or why it does not, stopping it when nothing of it runs any more
- New contract `/api/v3`, plugins of others: the topic `plugins` says which are installed and supported. TPPA (by Stefan Berg): start as a job, stop that ends the alignment or says it did not, pause, resume, and the last values also after the app was closed. Livestack (by Stefan Berg): start, stop, reset, color combinations, now on N.I.N.A. too, and the stacks with an id for each picture
- fix(filter offsets): the measurement no longer needs the Advanced API, waits for the last attempt when N.I.N.A.'s own autofocus tries again, and after a stop until the focuser is back
- The shutdown at the end of the night also stops a polar alignment with TPPA, and whatever else needs camera, mount or filter wheel is refused while one runs
- The shutdown at the end of the night also ends captures, cover movements, guiding starts and a slow warming that were started over `/api/v3`
- fix(mount): on PINS `mount/stop` also ends the slew to a guiding calibration position, that of the Guiding Coach and a cone error measurement, and answers when they have ended. Before, the second part of a calibration slew began after the stop
- fix(dome): the shutdown at the end of the night ends an opening of the roof that runs or still waits for a home, and refuses new ones over `/api/v3` while it runs. Before, a waiting one could open the closed roof again
- fix(guider): `internal-guider/stop` and `stop-guiding` end a calibration slew also when the guider is no longer connected
- fix(guider): a calibration that ends no longer lifts the lock of a newer one, so guiding cannot start while the mount still slews
- fix(cone error): an abort while a measurement is just starting is no longer lost
- The Advanced API can be reached through the plugin's port: `/api/nina/…` passes requests on to its `/v2/api/…`, `/ws/nina/socket` and `/ws/nina/tppa` its sockets, so an app needs only one address. When the Advanced API is not running they answer 503 at once
- Manual slewing through the new `/ws/mount`, the same on N.I.N.A. and PINS: the server stops the mount when the press ends for any reason (released, connection lost, 2 s of silence, mount parked or disconnected, plugin stopped), also while the driver is still busy with the move, repeats a stop the driver did not take or does not answer, never stops a slew, park or home that began afterwards, and refuses to move a mount that is parked or slewing. Any client may stop, which aborts every movement at once
- fix(mount): stopping a hand slew on PINS (`/ws/mount-control`) stops both axes at the same time, also when the stop of one fails, and a failed automatic stop is shown as a notification
- fix(mount): PINS no longer crashes when the app is closed or loses its connection while the mount is steered by hand (`/ws/mount-control`)
- Requires N.I.N.A. 3.3 (3.3.0.1073 or newer) or a PINS version based on it. N.I.N.A. 3.2 and older are no longer supported
- Night Summary: the settings no longer send the dashboard API key in clear text, and sessions, resend and delete use the plugin's official interface again. It needs Night Summary 3.3.0 or newer; with an older one, such as the 3.1.0 of current PINS versions, the Night Summary page does not work, the `/api/nightsummary` endpoints name the reason and `/api/nightsummary/status` reports `TooOld`
- Sequence on N.I.N.A.: linked templates are refreshed after loading and their content is protected like in N.I.N.A.'s editor, global variables of the previous sequence no longer stay behind after `load` and `clear`, and N.I.N.A. asks about unsaved changes after a trigger or condition was reordered in the app
- Sequence on N.I.N.A.: `POST /api/sequence/reset-status` resets only the chosen instruction, or a container with its content, and no longer everything after it, as it already was on PINS
- fix(sequence): loading a damaged sequence file no longer takes the global variables and constants away from the sequence that stays loaded
- fix(flats): on N.I.N.A. the flat assistant counts frames that could not be saved and names the reason, and says whether the sky was too dim or too bright for sky flats
- fix(images): on N.I.N.A. previews and raw image data respect the Bayer offsets (`XBAYROFF`/`YBAYROFF`), so colours are right for cameras and files that use them
- End of night: `POST /api/secure-observatory` runs the shutdown on the server, so it keeps going when the phone drops off Wi-Fi: stop the sequence and other jobs that hold devices (filter offset calibration, autofocus, flats, cone error measurement, guiding start with its calibration slew, guider dark library, Guiding Coach; not a lucky capture recording), abort the exposure, stop guiding, park (a mount without a park position goes to the pole with tracking off, and the dome then stays open), close the dome (only over a parked mount, and only counted when the dome reports closed), close the flat panel cover and switch its light off, warm the camera, disconnect every device (on pins also the guide camera; skipped when an earlier step failed). Body `{ park, closeDome, closeCover, warmCamera, disconnect, warmMinutes }`, all optional. `GET /api/secure-observatory` reports the steps, `POST /api/secure-observatory/cancel` stops the remaining ones; a second start while one runs returns the running one
- `GET /api/preflight/image-disk` reports the image folder, whether it exists and, when it does, its free space, for the app's check before a sequence starts
- Sequence: `POST /api/sequence/enable` and `POST /api/sequence/set` with `propertyName=Status` refuse an item or trigger that is running, or a container that holds one (409), since both wrote Created or Disabled over Running. `POST /api/sequence/reset` refuses while the sequence runs (409), as ninaAPI does. The running check also counts a trigger that runs between two items, and it is made on the UI thread right before the change
- Sequence: `POST /api/sequence/reset-status` refuses an item that is running or a container that holds one (409). Resetting a running container set it and its running child back to Created while the sequence still executed them
- Sequence editor API follows NINA's editor rules (400 with the reason): the instructions, triggers and conditions of a Smart Exposure, Take Many Exposures and the flat instructions can't be moved, removed, duplicated or added to any more, their settings stay editable; the start, target and end areas can't be moved, removed or duplicated and no instruction or condition is added into the sequence root (global triggers still are); the content of a linked template is read-only, and a linked template takes no triggers or conditions of its own, since NINA saves only the link; a container takes a trigger only once unless the trigger allows several, so Duplicate on a trigger is refused except for triggers that allow several (Custom, Reconnect). Structural edits through this API run one at a time, an edit whose target another client removed meanwhile, or that goes next to an instruction, trigger or condition another client moved to another container, answers 404, and triggers and conditions are added, moved and reordered under NINA's container lock
- Sequence: `POST /api/sequence/enable?enabled=true` only enables a disabled item, and `/set` with `propertyName=Status` only accepts Disabled, or Created for a disabled item; a finished item no longer runs a second time. An id from before a sequence was loaded through NINA, the Advanced API or MCP, or of a removed object, answers 404 instead of changing an object the sequence no longer runs. `POST /api/sequence/reset` resets without NINA's confirmation box
- Sequence: `GET /api/sequence/load` and `POST /api/sequence/clear` work like NINA's own load and clear: the previous sequence's user symbols are cleared, any saved container (not only a target) is put into a new sequence, linked templates are refreshed and the sequence is validated, and NINA's own save no longer overwrites the previously loaded file. The title follows NINA: a sequence file is named after the file, a loaded target or template becomes "Advanced Sequence" (it was named after the target), a cleared sequence "Sequence"; the title is `$$SEQUENCETITLE$$` in image file names
- Internal guider API: `GET /api/internal-guider/logs` lists the guide logs of the internal guider (one per night, newest first, with size, last write, whether it is being written and the host's time zone) and `GET /api/internal-guider/logs/{name}` sends one as text, gzip-compressed when the client accepts it; both also while the guider is not connected; see `INTERNAL_GUIDER_API.md`
- Internal guider API: `POST /api/internal-guider/coach/start?slew=stay|east|west` slews to a calibration position before the Guiding Coach starts, as before a calibration; Stop or `coach/cancel` cancel the slew; a running session, calibration or dark library build is refused before the mount moves; see `INTERNAL_GUIDER_API.md`
- Internal guider API: `POST /api/internal-guider/coach/start` takes `exposureTrial` (default true) to switch the coach's shorter-exposure trials (E, E2) on or off; dismissing the one-time `hint.longExposure` hides it for good; see `INTERNAL_GUIDER_API.md`
- Internal guider API: `POST /api/internal-guider/start-guiding?calibrate=true&slew=stay|east|west` slews to a calibration position (5° from the meridian on the celestial equator, like PHD2's Calibration Assistant) before calibrating; `stay` keeps the mount's side of pier; `/status` reports `calibrationSlew` while it runs; see `INTERNAL_GUIDER_API.md`
- Internal guider API: `POST /api/internal-guider/select-star` makes the star nearest a position in the guide frame the guide star while the guider is looping, for choosing the guide star by tapping it; see `INTERNAL_GUIDER_API.md`
- Keep advertising the `_touchnstars._tcp` service and its active port on
  Linux while sharing hostname ownership with the system Avahi daemon.
- Manual mount control works with mounts that are neither INDI nor pins' native OnStepX driver, e.g. ASCOM Alpaca: `/ws/mount-control` moves them through NINA's telescope mediator and reports parked or fixed axes as errors, and `/api/indi/mount/slew-rates` describes their AxisRates (one range continuous, fixed or gapped rates as discrete steps) for `POST /api/indi/mount/slew-rate`; previously the pad answered "No mount is currently connected"
- Raw image region statistics for the prepared image and the image history use the same bayer pattern as `/api/raw-image/prepared` and `/api/raw-image/history`: the pattern set in the profile, with Auto the frame's own pattern, else the connected camera's. With None, or Auto and no pattern anywhere, a colour frame is measured as one `L` channel

## 1.6.4.1
- Raw image region statistics take the region as fractions of the frame (#131): `fx`, `fy`, `fw`, `fh` (left, top, width, height, 0..1) replace `x`, `y`, `w`, `h` in pixels. The plugin maps them to full-resolution pixels, so a client only needs the size of the image it displays; the reply's `region` reports the pixel rectangle that was measured. A 1.6.4.0 plugin without this change answers the new parameters with `400 invalid-region`. Thanks to @mjm1138!

## 1.6.4.0
- fix(phd2): `set-algo-param` sends the value unchanged instead of adding 0.001, so 100 % weights can be set again (#116)
- fix(flats): the SkyFlat constructor is picked at runtime, so flat runs (all modes) work again on NINA 3.3 instead of failing with `MissingMethodException`
- Raw image region statistics (`/api/raw-image/{prepared|history|livestack}/region-stats`, #126): exact min, max, mean, median, MAD, clip fractions and pixel counts per channel for a rectangle in full-resolution pixels; colour frames are measured on the raw CFA samples. Raw-image JSON replies are now sent without a UTF-8 BOM. Thanks to @mjm1138 for this contribution!

## 1.6.3.0
- Atlas: new survey `nsns-cont` (NSNS DR0.2 RGB continuum, rgb8), orders 3–5

## 1.6.2.0
- Flat assistant runs on the plugin side (`/api/flats/multimode`, `/api/flats/status`, `/api/flats/stop`, `/api/flats/confirm-cover`): one or more filters with AutoExposure, AutoBrightness or SkyFlat, then optional dark flats per successful filter with the determined exposure time and the right filter. The run keeps going while the app is closed; the status reports `Workflow: 2`, the phase, per-filter results, the live ADU and its bit depth. Before the darks the run waits for a cover confirmation unless a flip-flat panel can close itself. An optional target name is stamped on the run's flat and dark frames. Same routes as the PINS fork's multi-filter controller.
- Linux/PINS builds define the `PINS` compile constant (NINA sources are ahead of the 3.1.2 packages, e.g. `ISymbolBroker`).
- Raw image data (`/api/raw-image/prepared`, `/history`, `/livestack`): 16-bit preview planes plus an exact full-resolution histogram (65536 bins per channel) and statistics for the app's histogram and client-side stretch; OSC frames are superpixel-debayered, responses are gzip-compressed
- Webapp: add AAPA Plugin
- fix(phd2): no more "PHD2 not connected" ERROR in the log when a client opens before the PHD2 connection is up (#1467)
- `/api/sequence/move` moves items, triggers and conditions across containers: the target sibling may sit in another container, and a container `targetId` without `insertAfter` moves into it; the object keeps its id, children and settings, a container cannot be moved into itself and the start/target/end areas stay in place

## ## 1.6.0.0 
- Atlas NSNS narrowband survey (CC BY-NC-SA 4.0): the survey endpoints take an optional `survey` (`dss` default, `nsns` colour composite ohs8, `nsns-ha`, `nsns-oiii`, `nsns-sii` single lines); NSNS tiles inside its Moc.fits coverage are fetched from simg.de, stored as JPEG q85 and served at `/celestia-atlas-data/surveys/nsns`; only one survey download runs at a time
- Sequencer API (`/api/sequence/*`): the SequenceController now runs on NINA and exposes the sequence as a tree — catalogue endpoints (`items`, `triggers`, `conditions`, `date-time-providers`, `metadata`), sequence files (`files`, `load`, `save`, `delete`), editing (`add`, `duplicate`, `move`, `remove`, `set`, `fields`, `enable`, `clear`, `info`) and run control (`start`, `stop`, `reset`, `reset-status`, `skip-to-end`, `skip-current-item`, `current`, `current-running-item`)
- New lightweight `/api/sequence/status` endpoint for polling the running sequence; item ids are kept in a thread-safe registry and the serializer is guarded against cycles
- Added `tools/sequence-roundtrip.mjs` to test sequence load/serialize round trips against a running plugin

## ## 1.5.0.0
- Persistent Celestia Atlas data (landscapes, DSS survey) now lives in `NINA\TnsCache` next to the other plugin data; an existing `NINA\Touch-N-Stars` tree is moved there once
- Atlas DSS survey download: new `/api/atlas/survey/*` endpoints (status, download, cancel, delete) fetch the DSS colour HiPS tile by tile onto the host as 512 px JPEG and serve it at `/celestia-atlas-data/surveys/dss` from the persistent data directory; resumable, one job at a time
- Atlas DSS survey delete now accepts an optional `keepOrder` to downgrade to a lower order instead of always wiping the whole survey

## 1.4.0.1
- fix(filesystem-preview): read the Bayer pattern from the file header, so OSC FITS/XISF frames offer the debayer option and render with their actual pattern

## 1.4.0.0
- feat(filesystem): add server-side preview/imageinfo endpoints

## 1.3.2.0
- Update Touch N Stars WebApp

## 1.3.1.0
- Update Touch N Stars WebApp

## 1.3.0.0
- Generated Celestia Atlas landscapes are now stored in the persistent N.I.N.A. user data; existing app-local landscapes are migrated without overwriting user content
- The `celestia-atlas-data` directory is now packaged and served

## 1.2.7.6

- Fixed PHD2 RPC responses being matched by id, to survive an event flood while guiding

## 1.2.7.5

- Fixed a missing DLL in the plugin package

## 1.2.7.4

- Added a Stellarium-Web landscape generator with automatic installation of new landscapes
- Fixed landscape generator path parsing

## 1.2.7.3

- Added an adjustable image stretch slider to the PHD2 settings

## 1.2.7.1

- Added filesystem/filebrowser endpoints and a FITS analysis / plate solve endpoint
- Added a generic proxy endpoint (`GET /api/proxy`)
- Added an endpoint to read file content as text
- Extended the plugin passthrough endpoints (plugin9-plugin59)
- Fixed JSON serialization for NINA 3.2.0 compatibility

## 1.2.7.0

- Added LX200 GPS mount support

## 1.2.6.0

- Added INDI driver list endpoints

## 1.2.5.0

- Various PHD2 fixes

## 1.2.4.0

- Added PHD2 shared-memory (SHM) communication and profile management (create/rename/select) endpoints
- Added reboot/shutdown support for PINS boxes and Linux

## 1.2.3.2

- Added Linux support

## 1.2.3.0

- Added a Metrics endpoint
- Added Bahtinov mask focuser support

## 1.2.2.0

- Filtered AvalonDock panes out of dialog handling

## 1.2.1.0

- Added mDNS discovery for automatic server detection
- Instance name now gets a suffix when the port changes

## 1.2.0.0

- Reworked dialog handling and the slew & center flow

## 1.1.6.0

- Added a Framing Assistant controller and Target Search endpoints
- Standardized dialog handling (confirm/cancel/timeout) across mount actions
- Added slew & center with cancel support
- Added a Meridian Flip dialog with step tracking

## 1.1.2.0 - 1.1.3.0

- Added filter wheel and rotator endpoints
- Added a Telescopius proxy integration
- Fixed PHD2 connection stability issues

## 1.1.1.0

- Added an endpoint to save settings
- Added autofocus-run detection

## 1.1.0.0

- Added comprehensive PHD2 guiding integration (REST API, star lost detection, parameter control, equipment status)
- Reworked image loading (no longer mirror-inverted); added guide star image/stats endpoints

## 1.0.5.0 - 1.0.9.0

- Added Favorites API endpoints (including rotation info, persisted to favorites.json)
- Reworked CORS handling (EmbedIO-based, preflight support)
- Added automatic port discovery, advanced-API-port and version endpoints
- Added Stellarium integration endpoints; fixed app reload routing (404 on refresh)
- Added shutdown/restart of the host PC (incl. forced shutdown, and while PHD2 is running)
- Added flats support, autofocus-finished indicator and AF watcher

## 1.0.0.2 - 1.0.4.4

- Initial REST API: proxy, network connection details, app endpoints, guiding start/stop, switch control
- Made CORS configurable
- Added Android app info

## 1.0.0.1

- Initial release
