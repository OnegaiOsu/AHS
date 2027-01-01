# AHS | Another Hitsound Software

AHS is a Windows app for hitsounding osu! maps. It started as a way to make hitsounding easier with drum stems: split the song, hear exactly what the drums are doing, place your hits to match and export them into your mapset. It has since grown into a mini DAW, heavily inspired by Ableton Live.

**Shoutout to the goat [OliBomby](https://github.com/OliBomby).** AHS reads, writes and exports osu! hitsounds with the core library of [Mapping Tools](https://github.com/OliBomby/Mapping_Tools).

If you need any help using the app, or just want to talk, message me on [my osu! profile](https://osu.ppy.sh/users/11849100).

<img src="readme-images/main-window.png" alt="The AHS main window with a hitsounded song open, showing the plug-in browser, the lanes and a MIDI clip" width="830">

*A hitsounded song in AHS: the browser on the left, the lanes in the middle and a MIDI clip below. The pictures on this page show different themes. Pick yours in **Settings > Look**.*

> **AHS is in alpha.** Expect rough edges, and keep a copy of any mapset you care about.

**[Download the latest version](https://github.com/OnegaiOsu/AHS/releases)** (Windows x64)

## Requirements

- Windows 10 (version 1809 or later) or Windows 11, 64-bit
- osu!stable. AHS works on its Songs folder, which osu!lazer does not have.
- **Heavily recommended: an NVIDIA GTX 16 or RTX graphics card** with driver 580 or newer. Splitting stems on the CPU is very slow with the current models, so if you don't have a supported GPU, untick **Split stems on import** on the Projects screen before selecting a song.

## Install

1. Download `AHS-<version>-setup.exe` from the [releases page](https://github.com/OnegaiOsu/AHS/releases). It is about 690 MB because the stem models are included. The smaller `update` file is only for AHS's own updater.
2. Run it. The installer is not signed, so Windows SmartScreen may warn you. Choose **More info**, then **Run anyway**.
3. Set up AHS on the first start.

<img src="readme-images/first-start.png" alt="The Set up AHS window, with the osu! Songs folder, sample folders and two downloads" width="620">

*Check your osu! Songs folder and add your sample folders. If you have a supported NVIDIA card, tick both downloads, then restart AHS once the GPU pack is installed.*

4. Import your first song.

<img src="readme-images/import-song.png" alt="The Projects screen, with Import a song and Split stems on import" width="450">

*Pick the audio file in your mapset's folder. Untick **Split stems on import** first if you don't have a supported GPU or don't need stems.*

## How it works

> **Warning:** if you are not familiar with Ableton Live, read this section fully before you start.

This is a basic guide to making your first hitsound project, plus some helpful keyboard shortcuts.

### 1. Set up the song

1. Make sure the timing is correct and consistent across difficulties. AHS takes the map's red lines for the grid.
2. Choose **File > Import a song…** and pick the audio file inside your mapset's folder, so AHS finds the timing.
3. AHS splits the drums into stems (kick, snare, toms, hi-hat, ride and crash) so you can hear what is really playing.

<img src="readme-images/stems.png" alt="The Stems group opened, with the drum, crash, hi-hat, kick, ride, snare and toms stems under the song" width="720">

*Click **Stems** under the song to open the drum stems. The speaker button plays a stem in place of the song.*

### 2. Arranging

There are two types of lanes:

| Lane | Key | Use it for |
| --- | --- | --- |
| **Sample lane** | `Ctrl+T` | One-shot samples: drums, percussion and effects |
| **MIDI lane** | `Ctrl+Shift+T` | Keysounding: melodies and chords played by a VST3 instrument |

**Sample lanes.** `Ctrl+T` asks which sound the lane is for. Each preset starts on the osu! sample set and hitsound that mappers commonly use for that sound:

| Preset | Sample set | Hitsound |
| --- | --- | --- |
| Kick | Drum | Hitnormal |
| Snare | Soft | Clap |
| Clap | Normal | Clap |
| Closed hat | Soft | Whistle |
| Open hat | Drum | Whistle |
| Toms | Drum | Clap |
| Crash | Soft | Finish |
| Ride | Soft | Whistle |
| Other sound (type a name) | Normal | Whistle |

You can change both for any lane when you export.

A new lane has no sample yet. Press `Ctrl+F` to search your sample folders, then press `Enter` on a sample to put it on the selected lane. The browser's **Closest** tab lists the samples that sound most like that drum in the song. It needs the stems.

<img src="readme-images/sample-lanes.png" alt="Sample lanes with hits, and the Closest tab listing snare samples for the selected lane" width="830">

*The **Closest** tab lists samples for the selected lane, here a snare. The coloured blocks are hits, with the stems' waveforms behind them.*

**Placing hits.** Press `B` for Draw mode, then click on a lane to add a hit or drag to fill the grid. Click a hit to delete it. `Ctrl+1` makes the grid finer, `Ctrl+2` makes it coarser and `Ctrl+3` switches to triplets. Press `G` to show or hide the stems' waveforms behind the lanes.

**Recording hits.** Arm a lane with its ● button, press **Rec**, then play and tap the lane's number key. `Ctrl+U` quantises what you recorded.

**MIDI lanes.** Open the browser's **Plug-ins** tab and click **Scan** so AHS finds your VST3 plug-ins. Scan again whenever you install new ones. Double-click an instrument to use it on the selected lane, then double-click in the piano roll to add notes. You can also bring in a file from another DAW with **File > Import MIDI…**.

<img src="readme-images/clip-view.png" alt="The clip view of a MIDI lane, with its notes in the piano roll and their velocities below" width="830">

*The clip view of a MIDI lane, with the piano roll on the right and the velocity of each note below it.*

**Listening.** `Space` plays and stops. `Ctrl+L` loops the selection. `T` slows the song down, to as little as 50 %, without changing its pitch.

### 3. Navigation

For all keyboard shortcuts, go to **Help > Keyboard shortcuts** in AHS, or press `?`.

| To do this | Press |
| --- | --- |
| Zoom in and out at the mouse pointer | `Ctrl` + mouse wheel |
| Zoom in and out at the playhead | `+` / `-` |
| Scroll along the song | `Shift` + mouse wheel, or the wheel over the ruler |
| Scroll up and down the lanes | Mouse wheel over the lanes |
| Make one track taller or shorter | `Alt` + mouse wheel over it |
| Fit the whole song across, or every track in the height | `W` / `H` |
| Zoom to the selection, and back again | `Z` / `X` |
| Move the start point | Click on an empty spot in a lane, with Draw mode off |
| Go back to the start of the song | `Home` |
| Follow the playhead | `F` |
| Switch between the **Clip** and **Device** views | `Tab` |
| Show or hide the browser | `Ctrl+Alt+B` |

### 4. Shaping the sound

- Add effects from the **Plug-ins** tab, AHS's own or VST3, to a lane, to a group (`Ctrl+G` groups the selected tracks) or to the whole mix on **Main**.
- AHS's own effects are Utility, Limiter, EQ, Transient shaper, Saturator, Filter, Bitcrusher and Short reverb.
- Press `A` to show a lane's automation. You can automate volume, pan, pitch and plug-in parameters, and the export renders the result into the hitsound files.
- Press `S` to solo the selected lanes and `0` to mute them. Muted lanes are left out of the export, so unmute them first. Solo does not affect the export.

<img src="readme-images/device-and-automation.png" alt="A kick lane with an automation curve, and its three effects in the Device view" width="830">

*An automation curve drawn over a kick lane. The **Device** view below shows the effects on that lane.*

### 5. Exporting to osu!

1. Press `Ctrl+Shift+R`, pick the mapset and tick the difficulties. One project can hitsound all of them, and more than one mapset: AHS keeps your ticks for each.
2. Click **Dry run**. It works on copies and shows what would change, the warnings, the mapset's size against osu!'s upload limit, and any clicks left without a sound of yours.
3. Close the map in the osu! editor, then write the files into the mapset. AHS backs up every file it replaces or removes, and can restore the mapset afterwards. Restoring brings back the map files from before the export, so any edits you made to them since are lost.
4. Open the map again to hear it.

> **Note:** after every export, I recommend still running your mapset through Mapping Tools' **Mapset Cleaner**.

<img src="readme-images/export-dry-run.png" alt="The export window after a dry run, with the changes, the tracks that are too loud, the warnings and the mapset size" width="620">

*After a dry run: what would change, the tracks to turn down and the warnings. The clicks left without a sound of yours are listed below them. The bar at the bottom shows the mapset's size.*

Hits that land on no object are dropped from that difficulty, so you can hitsound the whole song once and use it for every difficulty. Files are written as WAV or OGG, and you can add an `hs-preview` difficulty that plays every hitsound in the osu! editor, or write only that one.

## Where your files are

Projects are in `Documents\AHS\Projects`. If you used AHS 0.2.3 or earlier, they stay in `Documents\HSAssist\Projects`: HSAssist was the app's old name, and AHS keeps using the folders it finds under it. Uninstalling AHS leaves your projects in place.

A project from before 0.2.1 can't be opened in older versions once you have opened it in a newer one. The same goes for a project that uses one of the six effects added in 0.2.3. AHS backs up a project before upgrading it.

## Known issues

- Memory slowly grows while Serum 2's window is open and the song plays ([#23](https://github.com/OnegaiOsu/AHS/issues/23)).
- There are no audio tracks.

The rest are in the [issue list](https://github.com/OnegaiOsu/AHS/issues). If you report a bug, please include your AHS version, the plug-ins involved and what you did just before it happened.

## Tested plug-ins

- **Applied Acoustics Systems:** Lounge Lizard Session 4, Strum Session 2, Ultra Analog Session 2
- **FabFilter:** Micro, One, Pro-C 2, Pro-DS, Pro-G, Pro-L 2, Pro-MB, Pro-Q 3, Pro-R 2, Saturn 2, Simplon, Timeless 3, Twin 3, Volcano 3
- **もももんが:** FinalEncore
- **iZotope:** Nectar 4, and its Auto-Level, Backer, Breath Control, Compressor, DeEsser, Delay, Dimension, Equalizer, Gate, Pitch, Reverb, Saturation and Voices plug-ins
- **Klevgrand:** DAW Cassette, FreeAMP, R0Verb, SyndtSphere
- **Kushview:** Element, Element FX
- **ML Sound Lab:** Amped Roots
- **oeksound:** soothe2
- **Roland Cloud:** ZENOLOGY
- **Slate Digital:** Fresh Air
- **Splice:** Splice Bridge
- **Universal Audio:** UADx 1176 FET Compressor, A-Type Multiband Enhancer, Century Tube Channel Strip, Fairchild 660, Fairchild 670, Galaxy Tape Echo, LA-2A, LA-6176 Channel Strip, Oxide Tape Recorder, PolyMAX Synth, Pultec EQP-1A, Pultec HLF-3C, Pultec MEQ-5, Pure Plate Reverb, Showtime 64, Vibe Analog Machines Essentials
- **Valhalla DSP:** Delay, FreqEcho, Plate, Room, Shimmer, SpaceModulator, Supermassive, UberMod, VintageVerb
- **Xfer Records:** Serum 2, Serum 2 FX
- **Xynth Audio:** Chroma
- **Zynaptiq:** PITCHMAP

## Build from source

You need Windows x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/OnegaiOsu/AHS.git
cd AHS
.\scripts\run-desktop.cmd
```

This builds the app and its plug-in host, then opens AHS. The models are not in the repository, and importing a song needs them. The simplest way to get them is to install a release and copy its `models` folder (by default `C:\Program Files\AHS\models`) into the root of the repository.

A build run from the repository keeps its projects in `out\app\projects`, apart from those of an installed copy.

Run the tests with `dotnet test`. `installer\build.ps1` builds the installer and needs [Inno Setup 6](https://jrsoftware.org/isinfo.php).

## Credits

- [Mapping Tools](https://github.com/OliBomby/Mapping_Tools) by OliBomby. AHS uses its core library to read, write and export osu! hitsounds.
- [HTDemucs](https://github.com/facebookresearch/demucs) by Meta, for the drum stem.
- DrumSep by aufr33 and jarredou, for splitting the drums into kit pieces ([CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)).
- [Beat This!](https://github.com/CPJKU/beat_this) by Foscarin, Schlüter and Widmer, for finding the beat.
- [NAudio](https://github.com/naudio/NAudio) and [Avalonia](https://github.com/AvaloniaUI/Avalonia), for the audio and the interface.

The full list is in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Developed with Claude

AHS is developed with [Claude](https://claude.com/claude-code), Anthropic's AI model, using Claude Code.

AHS itself does not use Claude or any online AI. The models that split the song and find the beat run on your own PC.

## Licence

AHS's own code is under the [MIT licence](LICENSE). The models have their own licences. DrumSep, which comes with the installer, is for non-commercial use only.

AHS is not affiliated with or endorsed by osu! or ppy Pty Ltd. VST is a registered trademark of Steinberg Media Technologies GmbH.
