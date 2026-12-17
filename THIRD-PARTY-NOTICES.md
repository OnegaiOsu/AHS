# Third-party notices

HSAssist uses the following code under its own licence. Model weights are listed in README.md.

## Mapping Tools (Mapping_Tools.Core)

Source: https://github.com/OliBomby/Mapping_Tools (NuGet package Mapping_Tools.Core 2.0.9.2). MIT licence, as published in the repository's LICENCE file:

```
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

## NAudio.Vst3 (with NAudio.Core and NAudio.Midi 3.3.0)

Source: https://github.com/naudio/NAudio (NuGet package NAudio.Vst3 3.3.0), used only by the plug-in host (src/HSAssist.PluginHost). The host builds a patched copy of NAudio.Vst3 3.3.0 in third_party/NAudio.Vst3 (decompiled from the release, with a fix to the VST3 event size; see its README.md); NAudio.Core and NAudio.Midi 3.3.0 come from NuGet. Copyright © Mark Heath 2026. MIT licence (https://licenses.nuget.org/MIT); the permission notice is the same text as the one above.

VST is a registered trademark of Steinberg Media Technologies GmbH.

## libsndfile 1.2.2 (with libogg and libvorbis)

`third_party/libsndfile/libsndfile_x64.dll`, used to write Ogg Vorbis hitsound files. Copyright (C)
Erik de Castro Lopo and contributors; licensed under the GNU Lesser General Public License 2.1
(`third_party/libsndfile/COPYING`). It is loaded as a separate library and can be replaced with
another build of libsndfile 1.2.x. Source: https://github.com/libsndfile/libsndfile. The bundled
libogg and libvorbis are under the BSD 3-clause license (Xiph.Org Foundation).
