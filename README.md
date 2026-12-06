# Chronicle.Plugin.Discogs

[![Latest Release](https://img.shields.io/github/v/release/thegoddamnbeckster/Chronicle.Plugin.Discogs?label=Chronicle.Plugin.Discogs&color=a238ff)](https://github.com/thegoddamnbeckster/Chronicle.Plugin.Discogs/releases/latest)

Music metadata plugin for [Chronicle](https://github.com/thegoddamnbeckster/Chronicle), from [Discogs](https://www.discogs.com/).

Artists, albums (Discogs masters and releases), tracks, credits, labels, genres, styles, pressings and artwork.

**Plugin ID:** `chronicle.plugin.discogs`
**Version:** 1.1.0
**Auth:** a free Discogs application key and secret, or a personal access token

This application uses Discogs' API but is not affiliated with, sponsored or endorsed by Discogs.

---

## Setting it up

1. On discogs.com open **Settings → Developers** and create an application (or generate a personal access token).
2. In Chronicle, open **Plugins → Discogs** and enter the **Consumer Key** and **Consumer Secret**, or the **Personal access token**. A token wins if both are given.
3. Enter them yourself on that page. Chronicle stores plugin settings encrypted; they are sent only to Discogs.

Discogs allows 60 requests a minute. The plugin paces itself under that, so a large library takes a long while to fill; it never skips a record to go faster.

---

## What it does

| Media type | Levels | Notes |
|------------|--------|-------|
| `music` | Artist / Album / Track | An album is a Discogs **master** where one exists, else a **release**; a master lists its pressings |
| `people` | Artist | Found by Discogs id only, never by name |

- **Ids** are stored as `discogs:artist:N`, `discogs:master:N`, `discogs:release:N`, `discogs:track:master|release:N:key`. Paste a discogs.com address or `master:89116` into *Fix Match*.
- **Artists** have the "(2)" namesake number removed from the name, and the profile markup turned into plain text.
- **An artist's albums are its own only**: appearances, remixes and compilations by others are not its children, and a pressing of an album already listed is not a second album.
- **Lossless**: every field Discogs returned is kept under `chronicle.plugin.discogs` in the item's metadata.
- A search for one media type returns that type only.
- A master's pressing list is read for up to three pages (75 pressings); if Discogs has more, the list is marked incomplete rather than presented as whole.

---

## Not in 1.0

Planned, and waiting on changes in Chronicle itself: every pressing stored as a record in full, labels and companies as records of their own, the combined album score, importing a collection or wantlist, and writing changes back to Discogs. See the [design](https://github.com/thegoddamnbeckster/Chronicle/blob/develop/docs/plans/2026-12-04-discogs-plugin-design.md).

---

## Building and testing

```powershell
dotnet build
cd tests/Chronicle.Plugin.Discogs.Tests
dotnet test
```

The tests answer from recorded Discogs responses; none of them reaches the network or needs a credential.

`tools/probe/` holds read-only scripts that ask for your credentials at a masked prompt and never save them. Their output folder is git-ignored.

## License

MIT
