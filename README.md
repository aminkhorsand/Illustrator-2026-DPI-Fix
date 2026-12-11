# Illustrator 2026 DPI Fix (AI Export Fixer Pro)

Illustrator 2026 writes **96 DPI** into exported JPEG/PNG/TIFF files no matter
which resolution you choose. This Windows tool sets the DPI you want (e.g. 300)
**without re-encoding the image**: only the metadata bytes that hold the
resolution are changed, so pixels, quality and file size stay the same.

## What it updates
- JPEG: JFIF header, EXIF (XResolution/YResolution/ResolutionUnit), Photoshop
  ResolutionInfo, XMP `tiff:XResolution`/`tiff:YResolution`
- PNG: `pHYs` chunk (added before the image data if missing), EXIF and XMP
- TIFF: XResolution/YResolution/ResolutionUnit tags and Photoshop resources

The original file is never modified; a copy named `<name>_300dpi.<ext>` is
written next to it, then read back from disk and verified.

## Build
GitHub Actions builds a single self-contained `AIExportFixerPro.exe`
(see `.github/workflows/build.yml`). Locally:

```
dotnet publish src/DPIFix.App/DPIFix.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
