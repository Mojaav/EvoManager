# Credits

## Games and formats

- **Kunos Simulazioni**: Assetto Corsa and Assetto Corsa EVO, whose file formats this tool reads and writes. Assetto Corsa and Assetto Corsa EVO are trademarks of Kunos Simulazioni / 505 Games. No game content is included in this repository; everything is read from the user's own installation.
- **Firelight Technologies**: FMOD and FMOD Studio. FMOD is a trademark of Firelight Technologies. The FMOD bank and FSB5 notes come from FMOD's own tools and the game's `fmod.dll` / `fmodstudio.dll`; the Vorbis setup headers are read at run time from the user's `fmod.dll`, and none are shipped.

## Specifications

- Xiph.Org: the Vorbis I specification (identification header layout).
- Glenn Fowler, Landon Curt Noll, Kiem-Phong Vo: the FNV-1a hash (public domain).
- Bob Jenkins: lookup3 `hashlittle2` (public domain).
- ISO 3166-1 country codes and the UN M49 regions (`data/countries.tsv`).
- The IANA time zone database (`iso3166.tab`, `zone1970.tab`; public domain).

## Libraries (Rust crates)

| crate | licence | use |
|---|---|---|
| meshopt (meshoptimizer by Arseny Kapoulkine) | MIT / Apache-2.0 | mesh simplification |
| intel_tex_2 (Intel ISPC Texture Compressor) | MIT / Apache-2.0 | BC1 / BC4 / BC6H / BC7 encoding |
| texture2ddecoder | MIT / Apache-2.0 | DDS decoding |
| image | MIT / Apache-2.0 | PNG / JPEG / TGA decoding |
| lewton | MIT / Apache-2.0 | Vorbis decoding |
| vorbis_rs (libvorbis, aoTuV) | BSD-3-Clause | optional Vorbis encoding |
| liblzma (xz) | MIT / Apache-2.0 | share packages |
| zstd, zstd-safe, zstd-sys (Zstandard by Meta) | MIT, BSD-3-Clause | share packages (optional codec) |
| flate2 | MIT / Apache-2.0 | zlib (dynamic-track tiles) |
| zip | MIT | donor archive |
| md-5 | MIT / Apache-2.0 | content digests |
## aceconv

`Tools\aceconv.exe` is the command line converter from **ACECM — Assetto Corsa EVO Content Manager** by WhoaThatCombo, licensed under the **GNU General Public License v3.0**. Full licence text: `Tools\aceconv-LICENSE.txt`. Corresponding source: <https://github.com/WhoaThatCombo/AC-evo-content-manager->.

Modification shipped by EvoManager: at first run the converter binary is copied to `%LOCALAPPDATA%\EvoManager\tools\aceconv-compat.exe` and three stock tyre template paths are rewritten in place, because EVO 0.10 renamed them with a load index. The substitutions are applied to the original binary by `Ac1Converter.EnsureCompatibleConverter` and change nothing else:

```
content\cars\common_phsx\tyres\eco\eco_215_35_18.tyre          -> ...\eco\eco_215_45_17.tyre
content\cars\common_phsx\tyres\road\road_215_35_18.tyre        -> ...\road\road_215_40_19.tyre
content\cars\common_phsx\tyres\supercar\supercar_215_35_18.tyre-> ...\supercar\supercar_255_35_21.tyre
```

The original `Tools\aceconv.exe` is unmodified. During the native C# transition, `aceconv-compat.exe` remains used for the `car` and `check-car` commands; no game content is redistributed.

## Native C# `.kspkg` & Donor Port (EvoManager)

EvoManager replaces `aceconv make-donor` at runtime with a native C# implementation derived from **ACECM** (`src/io/kspkg.rs`, `src/donor.rs`, `src/donor_layout.tsv`, and `src/donor_local.tsv` by WhoaThatCombo), under the terms of the **GNU General Public License v3.0** (`Tools\aceconv-LICENSE.txt`):

- `Services\KspkgArchive.cs`: random-access `.kspkg` reader (64 MiB FNV-1a-64 sorted index table, 64-bit word XOR decryption) and atomic package writer (`KspkgWriter`).
- `Services\NativeDonorBuilder.cs` and `Assets\donor\donor_{layout,local}.tsv`: native C# builder producing `ks_modded_car.zip`, the four PBR reference materials (`refmats\*.material`), the `.carelectronics` template, and the BC7 Mode 6 tiled neutral `modded_brand` textures directly from the player's own `content.kspkg`, with dynamic stock tyre resolution for EVO 0.10+ load-index filenames (`_li84`, etc.).


