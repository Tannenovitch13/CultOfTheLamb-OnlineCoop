# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.4.0 — Testé en jeu par Bot + Revu par Claude Opus)

Correctif complet du bug **hors-map dans le vide sombre** à l'entrée des donjons et des salles, validé par un **test automatisé en direct dans le vrai jeu (Hôte + Client)** et une **revue Claude Opus** (9 cas limites corrigés).

## Ce qui est corrigé dans `v2.4.0`

### 1. Fin définitive du blocage hors-map (vide sombre à l'entrée des donjons)
- **Protection pendant la marche d'entrée (`BiomeGenerator`)** : suspension des réconciliations de position pendant les 2,5 s d'entrée de salle et pendant la marche d'entrée (`GoToAndStopping`) pour ne plus jamais tirer la Chèvre derrière la porte Sud fermée.
- **Test géométrique exact point-dans-polygone (`IsInsideRoom`)** : utilise les contours réels `CompositeCollider2D` (`RoomTransform`, couche `Island`) avec règle pair-impair — gère parfaitement les salles concaves, en L et à trous, et reste inactif (`null`) en Base et sur les territoires extérieurs (`Hub-Shore`, etc.).
- **Sauvetage automatique continu hors-limites (`TickLocalOutOfBounds`)** : chaque pair surveille son propre personnage ; s'il reste hors du polygone d'une salle pendant 1,5 s (hors cinématiques/transitions), il est automatiquement replacé à l'intérieur sur une case dégagée (testé et validé en jeu depuis `(0, -25)` dans le vide).
- **Déblocage anti-mur non-bloquant** : un mur bloque le glissement mais ne bloque jamais un rattrapage/sauvetage vers une position valide à l'intérieur de la salle.

### 2. Portes, changements de salles & intérieurs sécurisés
- **Client prenant une porte seul (`OnClientRoomChangeSuppressed`)** : si le Client entre dans une porte sans que l'Hôte ne change de salle dans les 2 s, la transition est annulée proprement, `Door.Used` et les colliders sont réinitialisés, et la Chèvre est replacée dans la salle.
- **Validation stricte de la scène et de la seed sur `RoomChange` et le watchdog de salle** : impossible d'appliquer des coordonnées de salle sur un ancien donjon.
- **Intérieurs (Temple, Cabane de Ratau, etc.)** : la Chèvre suit désormais proprement l'Agneau à l'intérieur même lorsque l'intérieur est à moins de 35 unités.
- **Bouton « Débloquer mon personnage » renforcé** : n'interrompt plus un chargement légitime en cours (< 8 s), ne téléporte jamais vers `(0,0,0)` arbitraire ni dans le vide, respecte l'état `IsKnockedOut` et utilise un résolveur de position sûre partagé.

### 3. Validé par test Bot en direct dans Cult of the Lamb
- **58/58 patchs Harmony** vérifiés sans erreur.
- **Test complet Hôte + Client** sur `Base Biome 1` -> `Dungeon1` (entrée + salle 2 + sauvetage forcé depuis le vide) -> `Hub-Shore` -> retour `Base Biome 1` : même seed de donjon, `polyInside=True`, caméra indépendante centrée (`targets=1`), animations directionnelles fluides (`ts=1.00`), 0 exception.

## Mise à jour

- **Auto-Updater actif** : si vous êtes en `v2.1.0+`, la `v2.4.0` se télécharge et s'installe automatiquement au lancement (puis relancez le jeu).
- **Installation manuelle** : extrayez **`COTLOnlineCoop-v2.4.0-Complete-WithBepInEx.zip`** (ou **`ModOnly.zip`**) dans `...\steamapps\common\Cult of the Lamb\`.
