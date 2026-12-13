# NAudio.Vst3 3.3.0, patched for HSAssist

The plug-in host (src/HSAssist.PluginHost) builds against this copy instead of the NuGet package
NAudio.Vst3 3.3.0. The source is the 3.3.0 release decompiled with ILSpy (ilspycmd 11.3), made to
build again (the COM source generator regenerates the interop code, so the decompiled generated
files were removed and the COM types marked `partial`), plus one fix:

- **`Vst::Event` was 72 bytes instead of the SDK's 48.** `NAudio.Vst3.Interop/Event.cs` declared the
  union as 48 bytes after a 24-byte header; the VST3 SDK's union is 24 bytes (its largest member,
  NoteExpressionTextEvent, is 24 bytes). `IEventList::getEvent` copies a whole `Event` into the
  plug-in's own `Event` variable, so 24 bytes past its end were overwritten on every note. Serum 2
  crashed in `process()` (access violation); others may have been silently corrupted. Now
  `UnionData[24]`. With it, Serum 2 renders notes.

NAudio is MIT licensed, copyright Mark Heath (see THIRD-PARTY-NOTICES.md). When a NAudio.Vst3
release fixes the Event size, go back to the package and delete this folder.

Also added: `Vst3Plugin.QueueProcessorParameter(id, value)`, which queues a value for the processor
without touching the edit controller (live playback sets automated parameters from the audio thread).
