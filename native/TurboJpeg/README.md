# TurboJPEG for Windows x64

LumineDesk uses the TurboJPEG API to encode preprocessed BGR pixels directly at a selected JPEG quality. Quality 95 keeps the original OpenCV path for byte compatibility. Each frame goes through one encoder.

The unmodified `bin/turbojpeg.dll`, `doc/LICENSE.md` and `doc/README.ijg` come from the [libjpeg-turbo 3.2.1 VC x64 installer](https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.1/libjpeg-turbo-3.2.1-vc-x64.exe). The application bundles the DLL and copies the notices to `ThirdParty/TurboJpeg`.

| File | SHA-256 |
|---|---|
| libjpeg-turbo-3.2.1-vc-x64.exe | `1f05bc3ed1585e6b12a8b0c24c8c5f07b1f6d90d01b4b709b331bedc9d6e5838` |
| turbojpeg.dll | `3dd7a8a99dd744b4f53d8c8108cca703abe25c99cc526fc6bfc49ce681f975fd` |

See [LICENSE.md](LICENSE.md) and [README.ijg](README.ijg).

This software is based in part on the work of the Independent JPEG Group.
