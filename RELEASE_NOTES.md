# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.3.0 — Revu par Claude Opus)

Correctifs complets sur les **chargements entre territoires**, la **caméra en ligne**, et le **glissement des personnages**, suivis d'une double revue de code (dont **Claude Opus**) avec correction de tous les bugs critiques et majeurs identifiés !

## Ce qui est corrigé dans `v2.3.0`

### 1. Chargements entre territoires & donjons (`MMTransition` / `LocationManager` / `BiomeGenerator`)
- **Synchronisation des graines dans `BiomeGenerator.GenerateRoutine` et `BiomeGenerator.Regenerate`** : fonctionne aussi bien sur l'entrée en donjon que sur les étages suivants (donjons 100 % identiques entre Hôte et Client).
- **Sous-territoires intérieurs synchronisés (`LocationManager.ActivateLocation`)** : entrer dans le Temple (`Church`), la Cabane de Ratau, le Phare ou les boutiques de Woolhaven charge le même intérieur chez le Client (avec file d'attente `PendingLocation` si la scène finit encore son chargement).
- **Transitions `MMTransition` fiabilisées** :
  - Diffusion dans `LoadScene()` **après** l'exécution du `CallBack` (les sauvegardes et variables de territoire sont toujours à jour).
  - Réinitialisation propre (`SafeResetTransition`) sans NRE et sans bloquer `cFadeOut` pour les transitions suivantes ; attente propre de la fin de `BufferScene` avant de charger la nouvelle scène.
  - Fermeture automatique des menus ouverts côté Client avant la transition, initialisation complète (`OnLoadComplete` + `ForceDifficulty`) au premier chargement, et `TransitionResume` sécurisé (n'affiche jamais un donjon avant la fin de génération).

### 2. Caméra en ligne indépendante (activée par défaut pour l'Hôte et le Client)
- **Hôte = caméra centrée sur l'Agneau**, **Client = caméra centrée sur la Chèvre** (sans tiraillement ni dézoom sauvage, avec option dans `F8` pour revenir en caméra partagée si souhaité).
- **`CameraFollowTarget.PlayerState` corrigé côté Client** : le `Look` de caméra suit désormais bien la direction de la Chèvre (et plus celle de l'Agneau).
- **Isolation complète** : `CameraFollowTarget.AddTarget` ignore l'autre joueur, `PlayerSpells` du joueur distant ne réinitialise plus l'offset de caméra local (`Finalizer`), les `CoopBlockers` invisibles sont désactivés en caméra indépendante, et la visée souris hors-champ ne s'inverse plus à 180°.

### 3. Fin du glissement (« mon pote glisse ») & fluidité des animations
- **Postfix sur `PlayerController.Update()`** (exécuté juste avant `SimpleSpineAnimator.Update()`) : empêche `PlayerController` d'écraser `CURRENT_STATE = Idle` et `Spine.AnimationState.TimeScale = 0` pendant les déplacements distants, normalise `facingAngle` sur `[0, 360)`, et restaure proprement l'animation de course après les animations spéciales.
- **Autorité unique pour la position de la Chèvre** (plus de va-et-vient / ping-pong entre Hôte et Client).
- **Protection anti-téléportation inter-scène / inter-salle** et rejet des paquets d'entrées hors-ordre (`Sequence`).
- **Correction NRE sur les Malédictions de la Chèvre** (`GeneralInputSource.GetLastActiveController`) et validation `TypeHash` des ennemis après `Health.team2.Shuffle()`.

## Mise à jour

- **Auto-Updater actif** : si vous êtes en `v2.1.0+`, la `v2.3.0` se télécharge et s'installe automatiquement au lancement (puis relancez le jeu).
- **Installation manuelle** : extrayez **`COTLOnlineCoop-v2.3.0-Complete-WithBepInEx.zip`** (ou **`ModOnly.zip`**) dans `...\steamapps\common\Cult of the Lamb\`.
