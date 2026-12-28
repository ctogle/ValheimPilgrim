# Pilgrim

Pilgrim introduces new mechanics that make it easier to avoid backtracking.

Features can be individually enabled or disabled in the config file. Settings live in `BepInEx/config/Pilgrim.yaml` and hot-reload on save. On a server, the server's settings are authoritative and apply to all connected players.

1. Activate forsaken powers from any item stand.
2. Sleep without changing spawn location.
3. Cart upgrades - more storage, map tracking, hand brake and quick release that don't require loving eye contact with the cart.
4. Ship upgrades - more storage, map tracking, no damage without nearby player, and a deck fire (mounted fire pit or resin torch).
5. Pilgrim's Cache - portable, upgradeable storage for a little bit of anything.
    - Crafted at the forge.
    - Upgrades provide more slots.
    - Its contents' weight can be scaled down so you can carry more.
    - Feeds all crafting and building like regular inventory space.
    - Can be kept on death, including its contents.
6. Instant weapon swap while sprinting or blocking.
7. Extended hammer reach - configurable multiplier for placing, removing, and copying build pieces.
8. Boon progression (experimental) - kills grant experience; each level lets you draw from stat-shaping boons and rare game-changing keystones, and surviving raids earns rerolls. All boons are lost on death.
9. Starred monsters (1 or 2 stars) always drop their trophy.
10. Hammer and hoe lose no durability while building, removing, or repairing within range of a covered workbench.
11. Randomized ritual mapping - each world remaps which offering invokes which ritual, so rituals must be rediscovered (disabled by default).
12. Fire offering rituals:
    - Seek the next altar
    - Seek your bed
    - Wake up at home
    - Seek a merchant
    - Seek the nearest dungeon
    - Seek a fellow pilgrim
    - Seek your corpse
    - Hunt the deer
    - Hunt the boar
    - Hunt the bear
    - Hunt the troll
    - Hunt the abomination
    - Hunt the wolf
    - Hunt the lox
    - Hunt the hare
    - Hunt the asksvin
    - Hunt the serpent
    - Restore your power
    - Fall without fear
    - Clear the skies
    - Walk on water
    - Bless your crops
    - Invoke the gods' bounty
    - Tame the flock
    - Ripen the mead
    - Kindle nearby fires
    - Mend your works
    - Become the mountain
    - Carry the shield
    - Raise a sanctuary
    - Raise a stand of trees
    - Raise stone
    - Carry great burdens
    - Call to the gods
    - Push the mist away
    - Ignite the structure
    - Summon Dyrnwyn
    - Summon Jotun Bane
    - Summon Krom
    - Summon Slayer
    - Summon Skull Splittur
    - Summon Himminafl
    - Summon Mistwalker

## Screenshots

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/cache.png)

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/boons.png)

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/ritual-hint.png)

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/legendary-weapon.png)

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/seek-birds.png)

![](https://raw.githubusercontent.com/ctogle/ValheimPilgrim/main/images/fire-wall.png)

## Commands

### Boons

| Command | Description |
|---|---|
| `pilgrim_boon_xp [n]` | grant boon XP (default 50) |
| `pilgrim_boon_level [n]` | gain N boon levels (default 1) |
| `pilgrim_boon_respec` | clear boons and reset to level 1 |
| `pilgrim_boon_keystone [name]` | grant a keystone by name (no argument lists them) |

### Rituals

| Command | Description |
|---|---|
| `pilgrim_show_ritual_map` | print the current offering→effect mapping |
| `pilgrim_shuffle_ritual_map` | reroll the mapping; all players relearn (host/server) |
| `pilgrim_reset_ritual_map` | restore the default mapping (host/server) |
| `pilgrim_ritual_history` | ritual usage history for this character |
| `pilgrim_forget [ritual\|all]` | reset ritual discovery |
| `pilgrim_learn [ritual\|all]` | unlock ritual discovery |
| `pilgrim_ritual_kit` | spawn one of each ritual ingredient into your inventory |

### World

| Command | Description |
|---|---|
| `pilgrim_traders` | trader met status and distances |
| `pilgrim_inspect` | identify the nearest structure and report its composition |
| `pilgrim_upgrade_cart` | upgrade the nearest cart (or Shift+E on the cart) |
| `pilgrim_clearenv` | cancel all Pilgrim weather overrides |
| `pilgrim_envstate` | show the world environment, time of day, raid, and wind |
| `pilgrim_playerstats` | show all players' stats and party spread |

Other debug and testing commands, not documented: `pilgrim_envlist`, `pilgrim_schedule`, `pilgrim_vfx_list`, `pilgrim_vfx_tune`, `pilgrim_bird`.

## Requirements

- [BepInExPack Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/)
- [YamlDotNet](https://thunderstore.io/c/valheim/p/ValheimModding/YamlDotNet/)

## Source

https://github.com/ctogle/ValheimPilgrim
