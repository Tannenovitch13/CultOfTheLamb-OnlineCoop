# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.1.1)

## Correctifs majeurs v2.1.1

- **Correction de la Chèvre invisible côté Hôte** : `PlayerFarming.Update()` supprimait automatiquement la Chèvre (`CoopManager.RemovePlayerFromMenu()`) juste après l'animation d'apparition dès que le PC de l'Hôte n'avait pas de 2e manette physique branchée. Le mod bloque désormais cette suppression automatique et surveille en continu que la Chèvre reste visible et active.
- **Le Client (Chèvre) peut maintenant couper du bois, miner la pierre, interagir et construire !**
  - Les interactions de la Chèvre (`Interactor.Interact`) ne sont plus bloquées côté Client et sont relayées à l'Hôte.
  - Synchronisation **bidirectionnelle** des structures (`StructureEvent` Hôte ↔ Client) : le Client peut ouvrir le menu de construction dans la Base et poser/déplacer/supprimer des bâtiments, qui se synchronisent instantanément chez l'Hôte.
  - Les touches de navigation dans les menus et le mode construction (`UIMenuBase` / `PlacementRegion`) utilisent toujours les contrôles locaux du joueur actif.
- **Diagnostic en direct dans le menu `F8`** : affichage des axes d'entrées distantes reçus en temps réel.
- **Correction `BufferScene`** : évite une initialisation prématurée du Client pendant les transitions internes d'Unity.

## Installation / Mise à jour

- Si vous êtes déjà en **v2.1.0**, l'**Auto-Updater** télécharge et installe **v2.1.1** automatiquement au lancement (puis relancez le jeu).
- Sinon, téléchargez **`COTLOnlineCoop-v2.1.1-Complete-WithBepInEx.zip`** (ou **`COTLOnlineCoop-v2.1.1-ModOnly.zip`**) et extrayez dans `...\steamapps\common\Cult of the Lamb\`.
