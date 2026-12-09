# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.6.0 — Production Ready, Double Audit Claude Opus + Test Live)

Refonte complète de la synchronisation **coffres & loot**, **cinématiques**, **changements de salle** et **actions en jeu** — validée par **2 audits Claude Opus complets + revue de diff finale** et un **test automatisé en direct Hôte + Client** dans *Cult of the Lamb* (**63/63 patchs Harmony OK, 0 erreur / 0 exception**).

## Ce qui est corrigé dans `v2.6.0`

### 1. Coffres, podiums et loot 100 % visibles côté Client
- **Fin du bug des coffres vides (`InventoryItem.Spawn` sans `null`/NRE)** :
  - Avant `v2.6.0`, `InventoryItem.Spawn` renvoyait `null` côté Client, ce qui faisait planter (`NullReferenceException`) les coroutines de `Interaction_Chest` / `Interaction_ChestBossRoom` dès le premier objet.
  - Désormais, le Client instancie un objet temporaire recyclé proprement dans `LateUpdate()`, et l'Hôte diffère l'envoi de `PickupSpawn` à `LateUpdate()` **après** que le coffre ait configuré la vitesse/direction (`SetInitialSpeedAndDiraction`), la distance d'aimantation, la quantité et les données `FoundItemPickUp` (décorations, skins, tenues, armes, malédictions, reliques).
  - IDs de pickups toujours frais même après recyclage `ObjectPool`, et gestion `_collectedEarlyPickups` si l'Hôte ramasse un objet avant l'arrivée du Client dans la salle.
- **Révélation & ouverture visuelle des coffres (`ChestSync`)** : l'Hôte synchronise l'apparition, la couleur (`Wooden`/`Silver`/`Gold`) et l'ouverture des coffres de salle et de boss.
- **Podiums d'armes, malédictions et reliques (`PodiumSync`)** : le Client voit exactement les mêmes armes/malédictions/reliques, niveaux et icônes sur chaque podium sans relancer le tirage aléatoire.
- **Coffres de ressources et structures de Base (`StructureInventory`)** : synchronisation à 2 Hz (et juste avant chaque interaction) de l'inventaire des coffres de collecte (`Interaction_CollectResourceChest`), silos, raffineries et coffres d'offrandes, avec rafraîchissement visuel `UpdateChest()`.

### 2. Synchronisation blindée après les cinématiques
- **`InCinematic` étendu à `LetterBox.IsPlaying` + `MMConversation.isPlaying`** (couvre les intros de boss, rituels, tutoriels et dialogues).
- **Récupération post-cinématique complète (`TickCinematicRecovery`)** : si une cinématique partagée se termine chez l'Hôte mais laisse le Client bloqué, le mod ferme proprement `MMConversation` / `LetterBox`, appelle `OnConversationEnd()`, réinitialise les cibles caméra sur le joueur local et libère les états bloqués (`InActive` / `CustomAnimation`), **sans jamais fermer un dialogue personnel du Client**.
- **Récupération de la Chèvre côté Hôte (`_goatStateMismatch > 0,6 s`)** + limite de 5 s sur `GoToAndStopping` pour ne plus jamais figer un avatar après une marche de cinématique interrompue.
- Le watchdog de la Chèvre et la synchro K.O. sont mis en pause pendant les cinématiques/transitions.

### 3. Changements de salle & fin des désyncs forcés
- **Vidage propre des caches sur `BiomeGenerator.OnBiomeLeftRoom`** + **file unique de changement de salle (`TickPendingRoom`)** sur `OnBiomeChangeRoom` (empêche les chevauchements et les portes supprimées en retard).
- **Étiquetage par salle `(seed, x, y)`** sur ennemis, projectiles, dégâts, coffres, podiums et loot : les ticks non fiables d'anciennes salles sont ignorés et les paquets fiables de la nouvelle salle (`PickupSpawn`, `ChestSync`, `PodiumSync`, `DamageEvent`) sont **mis en file et rejoués automatiquement dès l'arrivée dans la salle**.
- **Interactions partagées à autorité unique** : la Chèvre côté Client envoie la requête (avec anti-spam 0,25 s), l'Hôte l'exécute **une seule fois** et la renvoie — fini les doubles ouvertures/actions et les désyncs forcés (les menus personnels restent 100 % locaux).
- **Fin des doublons de sorts/reliques/tarots/projectiles** (`HandleCombatAction`, `Prefix_AddTrinket`, projectiles joueurs natifs autorisés dans `CreateProjectiles`).
- **Ennemis & watchdogs fiabilisés** : correspondance stricte par `TypeHash`, lissage indexé par référence `Health`, déduplication des morts, ticks `WorldStateTick` numérotés (`_tickSeq`) rejetant les paquets en retard, watchdogs sur horloge réelle (`Persisted`) et synchro bidirectionnelle des portes (`RoomCompleted` / `CloseAll`) uniquement dans la même salle.
- **Sécurisation de `CapturePlayerState`** (plus aucune NRE lors de l'envoi du `WorldSnapshot` juste après l'apparition de la Chèvre) + avertissement clair si Hôte et Client n'ont pas la même version.

## Mise à jour (IMPORTANT : les 2 joueurs doivent être en `v2.6.0`)

- **Auto-Updater actif** : si vous êtes en `v2.1.0+`, la `v2.6.0` se télécharge et s'installe automatiquement au lancement (puis relancez le jeu sur les 2 PC).
- **Installation manuelle** : extrayez **`COTLOnlineCoop-v2.6.0-Complete-WithBepInEx.zip`** (ou **`ModOnly.zip`**) dans `...\steamapps\common\Cult of the Lamb\`.
