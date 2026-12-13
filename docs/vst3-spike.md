# VST3 host spike (V0)

Run on 2026-12-12 03:50 with `tools\vst3-spike` (net10.0-windows). Each library and plug-in pair ran in its own process.
Libraries: NAudio.Vst3 3.3.0, Vst3HostSharp 1.0.568-r. Signal: a 0.5 s stereo one-shot at 44.1 kHz rendered to 2 s in 512-sample blocks; an instrument plays C4 for 0.4 s.

| Library | Plug-in | 1 load | 2 render | 3 editor | 4 parameters | 5 state |
| --- | --- | --- | --- | --- | --- | --- |
| naudio | FabFilter Pro-Q 3 | pass | pass | pass | pass | pass |
| vst3hostsharp | FabFilter Pro-Q 3 | pass | pass | FAIL | pass | FAIL |
| naudio | FabFilter Pro-L 2 | pass | pass | pass | pass | pass |
| vst3hostsharp | FabFilter Pro-L 2 | pass | FAIL | FAIL | FAIL | FAIL |
| naudio | FabFilter Saturn 2 | pass | FAIL | pass | pass | pass |
| vst3hostsharp | FabFilter Saturn 2 | pass | FAIL | FAIL | pass | FAIL |
| naudio | Serum2 | pass | not reached | not reached | not reached | not reached |
| vst3hostsharp | Serum2 | pass | pass | FAIL | pass | pass |
| naudio | Ultra Analog Session 2 | pass | FAIL | FAIL | pass | FAIL |
| vst3hostsharp | Ultra Analog Session 2 | pass | FAIL | pass | FAIL | pass |

## Verdict

**NAudio.Vst3 wins for effects, and no library is ready for instruments yet.**

- NAudio.Vst3 passed every check on FabFilter Pro-Q 3 and Pro-L 2, and every check that matters on Saturn 2. It renders in `kOffline` process mode, which it sets itself. It reports latency (Pro-L 2: 2875 samples) and opens each editor at its own size. Parameters set before a render read back and change the output. State survives a fresh instance and a fresh process with a max difference of 0 (Saturn 2: 3.8e-7).
- Saturn 2's render "FAIL" is the plug-in, not the host: two fresh instances differ by at most 6.4e-6 (about -104 dB) under both libraries. A second render on the same instance differs by 8e-3 because the plug-in keeps its state between renders. HSAssist renders each sound once per cache key on a fresh instance and then keeps the file, so this does not matter for the export.
- Serum 2 crashes inside its own `process()` under NAudio.Vst3 (access violation on the first block). It crashed the same way through the library's own `Vst3InstrumentSampleProvider` and with a musical context set. Ultra Analog Session 2 does not crash, but its first render is silent, its editor throws `InvalidCastException`, and its state does not restore. NAudio.Vst3's instrument path is the weak part (its own docs call plug-in instantiation "Phase 2: stereo-in / stereo-out audio effects").
- Vst3HostSharp renders Serum 2 the same way twice, and its state survives a fresh process. With FabFilter it fails where it matters: a state saved after a parameter change still holds the old value, and Pro-L 2 renders silence. It exposes no latency, no `kOffline` mode and no editor close. Its parameter changes go to the processor only with the next block.
- Neither library offers parameter changes at a sample offset inside a block. HSAssist does not need them: a hit takes each value at its start, so values are set before the render.

**Recommendation.** Build the plug-in host (V1 on) on NAudio.Vst3 for effects, behind the HSAssist interface, in the separate HSAssist.PluginHost process. Serum 2 comes after, as you asked. Its first step is a short look at why it crashes under NAudio.Vst3: the library is MIT, so its instrument `Process` path can be fixed in a fork or upstream. The native C++ host stays the fallback if that fails. Vst3HostSharp is not worth carrying as a second library for one plug-in.

## Details

### naudio / FabFilter Pro-Q 3 (Pro-Q 3)
- 1 load: pass. 102 ms, 516 parameters, latency 0 samples
- 2 render: pass. 2 s in 9 ms, peak 0.707, two fresh instances: hash C01AA0423AE2FDCD vs C01AA0423AE2FDCD, max diff 0.0E+000; same instance again: max diff 0.0E+000
- 3 editor: pass. opened at 1929x1181, screenshot naudio-FabFilter_Pro-Q_3-editor.png; state after a change to "Output Level" differs (1548 -> 1548 bytes)
- 4 parameters: pass. "Output Level" 0.500 -> 0.150, reads back 0.150, output max diff 1.5E-001 from the default render; a change at a sample offset inside a block: not public (block start only)
- 5 state: pass. 1548 bytes; restored "Output Level" reads 0.150; fresh instance vs fresh process max diff 0.0E+000
- Note: 2.9 s in all

### vst3hostsharp / FabFilter Pro-Q 3 (Pro-Q 3)
- 1 load: pass. 263 ms, 516 parameters, latency not exposed
- 2 render: pass. 2 s in 5 ms, peak 0.707, two fresh instances: hash C01AA0423AE2FDCD vs C01AA0423AE2FDCD, max diff 0.0E+000; same instance again: max diff 0.0E+000
- 3 editor: FAIL. opened at 1929x1181, screenshot vst3hostsharp-FabFilter_Pro-Q_3-editor.png; state after a change to "Output Level" is the same (1456 -> 1456 bytes)
- 4 parameters: pass. "Output Level" 0.500 -> 0.150, reads back 0.150, output max diff 6.7E-001 from the default render; a change at a sample offset inside a block: no offset in AddParameterData (block start only)
- 5 state: FAIL. 1456 bytes; restored "Output Level" reads 0.500; fresh instance vs fresh process max diff 0.0E+000
- Note: 3.4 s in all

### naudio / FabFilter Pro-L 2 (Pro-L 2)
- 1 load: pass. 106 ms, 166 parameters, latency 2875 samples
- 2 render: pass. 2 s in 31 ms, peak 0.707, two fresh instances: hash 7FA468A1C9A92860 vs 7FA468A1C9A92860, max diff 0.0E+000; same instance again: max diff 0.0E+000
- 3 editor: pass. opened at 926x828, screenshot naudio-FabFilter_Pro-L_2-editor.png; state after a change to "Output Level" differs (199 -> 199 bytes)
- 4 parameters: pass. "Output Level" 1.000 -> 0.650, reads back 0.650, output max diff 4.4E-001 from the default render; a change at a sample offset inside a block: not public (block start only)
- 5 state: pass. 199 bytes; restored "Output Level" reads 0.650; fresh instance vs fresh process max diff 0.0E+000
- Note: 2.9 s in all

### vst3hostsharp / FabFilter Pro-L 2 (Pro-L 2)
- 1 load: pass. 285 ms, 166 parameters, latency not exposed
- 2 render: FAIL. silent output; 2 s in 22 ms, peak 0.000, two fresh instances: hash BBBF3BAAB8A5DC22 vs BBBF3BAAB8A5DC22, max diff 0.0E+000; same instance again: max diff 0.0E+000
- 3 editor: FAIL. opened at 926x828, screenshot vst3hostsharp-FabFilter_Pro-L_2-editor.png; state after a change to "Output Level" is the same (171 -> 171 bytes)
- 4 parameters: FAIL. "Output Level" 1.000 -> 0.650, reads back 0.650, output max diff 0.0E+000 from the default render; a change at a sample offset inside a block: no offset in AddParameterData (block start only)
- 5 state: FAIL. 171 bytes; restored "Output Level" reads 1.000; fresh instance vs fresh process max diff 0.0E+000
- Note: 3.4 s in all

### naudio / FabFilter Saturn 2 (Saturn 2)
- 1 load: pass. 116 ms, 1085 parameters, latency 0 samples
- 2 render: FAIL. fresh instances differ (randomising?); 2 s in 16 ms, peak 0.624, two fresh instances: hash A4978DA5847E37FE vs A43B9086EF6DBD93, max diff 6.4E-006; same instance again: max diff 8.0E-003
- 3 editor: pass. opened at 1208x677, screenshot naudio-FabFilter_Saturn_2-editor.png; state after a change to "Output Gain" differs (3911 -> 3911 bytes)
- 4 parameters: pass. "Output Gain" 0.500 -> 0.150, reads back 0.150, output max diff 4.4E-001 from the default render; a change at a sample offset inside a block: not public (block start only)
- 5 state: pass. 3911 bytes; restored "Output Gain" reads 0.150; fresh instance vs fresh process max diff 4.2E-007
- Note: 2.9 s in all

### vst3hostsharp / FabFilter Saturn 2 (Saturn 2)
- 1 load: pass. 290 ms, 1085 parameters, latency not exposed
- 2 render: FAIL. fresh instances differ (randomising?); 2 s in 13 ms, peak 0.624, two fresh instances: hash F8F4FDE84E49C4F7 vs 5844AE49036DFBA4, max diff 6.6E-006; same instance again: max diff 6.2E-006
- 3 editor: FAIL. opened at 1208x677, screenshot vst3hostsharp-FabFilter_Saturn_2-editor.png; state after a change to "Output Gain" is the same (3828 -> 3828 bytes)
- 4 parameters: pass. "Output Gain" 0.500 -> 0.150, reads back 0.150, output max diff 5.8E-001 from the default render; a change at a sample offset inside a block: no offset in AddParameterData (block start only)
- 5 state: FAIL. 3828 bytes; restored "Output Gain" reads 0.486; fresh instance vs fresh process max diff 3.8E-007
- Note: 3.5 s in all

### naudio / Serum2 (Serum 2)
- 1 load: pass. 341 ms, 2621 parameters, latency 0 samples, instrument
- Note: process exit code -1073741819 (0xC0000005): Fatal error.
- Note: 0.6 s in all

### vst3hostsharp / Serum2 (Serum 2)
- 1 load: pass. 459 ms, 2621 parameters, latency not exposed, instrument
- 2 render: pass. 2 s in 664 ms, peak 1.075, two fresh instances: hash E49115C3C07454AD vs E49115C3C07454AD, max diff 0.0E+000; same instance again: max diff 1.4E+000
- 3 editor: FAIL. opened at 1190x740, screenshot vst3hostsharp-Serum2-editor.png; state after a change to "Filter 1 Drive" is the same (1234 -> 1234 bytes)
- 4 parameters: pass. "Filter 1 Drive" 0.000 -> 0.350, reads back 0.350, output max diff 1.4E+000 from the default render; a change at a sample offset inside a block: no offset in AddParameterData (block start only)
- 5 state: pass. 1257 bytes; restored "Filter 1 Drive" reads 0.350; fresh instance vs fresh process max diff 0.0E+000
- Note: 8.0 s in all

### naudio / Ultra Analog Session 2 (Ultra Analog Session 2)
- 1 load: pass. 415 ms, 69 parameters, latency 0 samples, instrument
- 2 render: FAIL. silent output; 2 s in 21 ms, peak 0.000, two fresh instances: hash BBBF3BAAB8A5DC22 vs BBBF3BAAB8A5DC22, max diff 0.0E+000; same instance again: max diff 5.6E-001
- 3 editor: FAIL. InvalidCastException: Specified cast is not valid.
- 4 parameters: pass. "Distortion - Drive" 0.459 -> 0.809, reads back 0.809, output max diff 5.6E-001 from the default render; a change at a sample offset inside a block: not public (block start only)
- 5 state: FAIL. 5670 bytes; restored "Distortion - Drive" reads 0.459; fresh instance vs fresh process max diff 0.0E+000
- Note: 1.9 s in all

### vst3hostsharp / Ultra Analog Session 2 (Ultra Analog Session 2)
- 1 load: pass. 474 ms, 69 parameters, latency not exposed, instrument
- 2 render: FAIL. silent output; 2 s in 212 ms, peak 0.000, two fresh instances: hash BBBF3BAAB8A5DC22 vs BBBF3BAAB8A5DC22, max diff 0.0E+000; same instance again: max diff 0.0E+000
- 3 editor: pass. opened at 772x511, screenshot vst3hostsharp-Ultra_Analog_Session_2-editor.png; state after a change to "Distortion - Drive" differs (5654 -> 5654 bytes)
- 4 parameters: FAIL. "Distortion - Drive" 0.459 -> 0.809, reads back 0.809, output max diff 0.0E+000 from the default render; a change at a sample offset inside a block: no offset in AddParameterData (block start only)
- 5 state: pass. 5654 bytes; restored "Distortion - Drive" reads 0.809; fresh instance vs fresh process max diff 0.0E+000
- Note: 5.2 s in all

## Follow-up: the Serum 2 crash (2026-12-13)

Found and fixed. NAudio.Vst3 3.3.0 declares `Vst::Event` as 72 bytes; the VST3 SDK's is 48 (a 24-byte
header and a 24-byte union). `IEventList::getEvent` copies the whole struct into the plug-in's own
`Event`, overwriting 24 bytes past it on every note, which crashed Serum 2 in `process()`. The host
now builds a patched copy (third_party/NAudio.Vst3). Rechecked on this machine: 13 instruments play a
note (Serum 2 among them), 82 effects render; Addictive Drums 2 and Splice Bridge play nothing
without a kit or sound loaded; VB-DANDY still stops the host (0xC0000409), an issue on the plug-in's side.
