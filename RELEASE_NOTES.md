# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.2.0 — Anti-Softlock & Stabilité)

Mise à jour majeure de fiabilisation pour une partie complète du début à la fin sans blocage ni désynchronisation :

## Améliorations & Correctifs préventifs (`v2.2.0`)

- **Donjons 100 % identiques sans condition de course** : la graine (`Seed`) de chaque donjon est désormais générée et envoyée par l'Hôte **avant** le chargement de la scène, puis imposée aux deux joueurs — les salles, portes, ennemis et boss sont garantis identiques même si le Client charge plus vite que l'Hôte.
- **Anti-Alt-Tab (`Application.runInBackground = true`)** : faire Alt-Tab (Discord, navigateur, etc.) ne met plus le réseau en pause et ne provoque plus de déconnexion ou de lag.
- **Watchdogs automatiques Anti-Softlock** :
  - **Désync de scène** : si le Client reste dans une autre scène que l'Hôte (> 4s), resynchronisation automatique vers la scène de l'Hôte (`RequestResync`).
  - **Désync de salle en donjon** : si le Client est dans une autre salle que l'Hôte (> 0.75s), passage automatique dans la bonne salle (`ExecuteRemoteRoomChange`).
  - **Dialogue / Cinématique bloquée** : si l'Hôte a déjà fermé une conversation mais qu'elle reste figée chez le Client (> 2s), fermeture automatique propre.
  - **État KO / Réanimation** : réconciliation automatique de `IsKnockedOut` entre Hôte et Client.
  - **Menus UI jamais bloqués côté Client** : `UINavigatorNew.AllowInputOnlyFromPlayer` ne peut plus verrouiller les contrôles du Client dans un menu Tarot/Relique/Construction/Pause.
- **Anti-accrochage obstacles pour la Chèvre** : le Client envoie sa position en plus de ses entrées, permettant à l'Hôte de débloquer automatiquement la Chèvre si elle se coince sur un coin de rocher ou d'arbre à cause de la latence.
- **Interpolation fluide 60+ FPS des ennemis** : les ennemis côté Client sont désormais interpolés à chaque frame (plus de saccades à 20 Hz).
- **Synchronisation des Cartes de Tarot (`TrinketManager`) et des Améliorations du Culte / Doctrines (`UpgradeSystem`)**.
- **Boutons d'urgence dans le menu `F8`** : **« Débloquer mon personnage (Anti-Softlock / TP partenaire) »** et **« Resynchroniser monde »** côté Client.

## Mise à jour

- **Auto-Updater actif** : si vous êtes en `v2.1.0+`, la `v2.2.0` se télécharge et s'installe automatiquement au lancement (puis relancez le jeu).
- **Installation manuelle** : extrayez **`COTLOnlineCoop-v2.2.0-Complete-WithBepInEx.zip`** (ou **`ModOnly.zip`**) dans `...\steamapps\common\Cult of the Lamb\`.
