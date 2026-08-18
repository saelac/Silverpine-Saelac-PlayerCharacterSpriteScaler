# Player Character Sprite Scaler

Version 1.4.0 is a BepInEx plugin for Silverpine's custom player-character
editor. It provides separate X/Y controls for:

- small world art: idle, nude, up, down, left, and right sprites
- large dialog art: base portrait, nude portrait, and facial expressions

The large-art controls also include a lossless **Flip left/right** toggle. It
mirrors the base portrait, nude portrait, and every facial expression together
so their canvases and expression alignment remain identical. The selected flip
is baked directly into the standard PNG fields. It does not use reversible
facing metadata; flipping and saving again restores the previous orientation.

The compact IMGUI window is resolution-aware, defaults to the bottom-left,
stays onscreen, and can be dragged. Small previews update in the character
editor. Large previews update only in the game's **Set Offset** portrait
positioning screen.

## Portable SILC output

All visible scaling is baked into standard fields that unmodded Silverpine
already understands:

- small-world PNG dimensions are resized with nearest-neighbor sampling
- large-art canvases keep their original dimensions and are corrected
  horizontally with bilinear sampling
- large Y is folded into the standard uniform `dialogSpriteScale`

This decomposition produces the requested total large X/Y scale while using
the game's own uniform transform for Y. Consequently, the original dialogue
`RectTransform` pivot, position, and offset remain the anchor. Base, nude, and
expression PNG dimensions stay compatible with the expression merger.

Someone without the plugin can load the `.silc` and see the scaled result.

## Reversible sidecar backups

The main character `.silc` contains only the baked fields understood by
unmodded Silverpine. Pristine recovery data is stored separately under:

`Definitions/PlayerCharacterSpriteScalerBackups/`

Each `PlayerCharacter_NAME.scaler-backup.silc` sidecar contains:

- the pristine source PNGs
- the original uniform dialog scale
- the selected small and large X/Y values

Facing is intentionally not part of the reversible metadata because a
horizontal pixel flip is lossless.

Silverpine does not scan this backup subfolder. With the plugin installed,
editing the character restores the pristine sources and slider values from its
sidecar before creating previews. Resetting to 1:1 and saving therefore
restores the original pixels without inverse-resampling or cumulative quality
loss.

The reversible source metadata begins with files saved by version 1.2.0.
Version 1.4.0 reads the older embedded metadata and moves it into a sidecar the
next time that character is saved. That resave removes the embedded backup and
shrinks the main SILC. Share only the main SILC for a portable baked character;
also share its matching sidecar when another plugin user needs reversible
editing.
Characters saved by older scaler versions can be migrated, but older files did
not contain pristine small-sprite sources, so already-baked legacy small art
becomes that file's recovery baseline.

## Credits

Created by **Saelac and ChatGPT**.
