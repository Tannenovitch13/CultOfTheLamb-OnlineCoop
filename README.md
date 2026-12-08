# Cult of the Lamb — Mod Co-op En Ligne (`COTLOnlineCoop`)

Mod BepInEx 5 + Harmony qui transforme la mécanique de **multijoueur local existante** de *Cult of the Lamb* (l'Agneau & la Chèvre via `CoopManager`) en **multijoueur en ligne** !

## Comment ça fonctionne

Le mod réutilise directement le système de co-op local natif du jeu :
- **Hôte = Agneau (`PlayerFarming.players[0]`)** : fait tourner la partie autoritative (sauvegarde, IA des ennemis, culte, génération des donjons).
- **Client = Chèvre (`PlayerFarming.players[1]`)** : reçoit un snapshot compressé (`MessagePack`) de la sauvegarde de l'Hôte en mémoire (les sauvegardes locales du Client sont protégées et jamais écrasées), rejoint exactement la même scène / le même donjon (même `Seed` de `BiomeGenerator`), et contrôle la Chèvre localement avec son propre clavier/souris ou sa manette.
- **Injection d'entrées virtuelles (`InputPatches`)** : toutes les actions Rewired du joueur distant (déplacement, roulade, attaque, attaque lourde, malédiction, relique, interactions, visée souris projetée en coordonnées monde, etc.) sont injectées directement dans `InputSource` et `GeneralInputSource`. Les deux joueurs peuvent même jouer tous les deux au **clavier + souris** simultanément !
- **Synchronisation complète v2.0 (`FullWorldSync`, `FullSyncPatches`, `WorldSyncPatches`)** :
  - **Joueurs** : positions, orientation, animations Spine + flip (`ScaleX`), tous les cœurs (rouges, bleus, noirs, esprits, feu, glace), ferveur (`FaithAmmo`), armes, malédictions, reliques et charges, KO / réanimation.
  - **Attaques & Dégâts autoritatifs** : coups de mêlée (`PlayerWeapon.DoAttack`), malédictions (`PlayerSpells.CastSpell`), reliques (`PlayerRelic.UseRelic`), et tous les dégâts / morts (`Health.DealDamage` / `Health.Kill`) rejoués à l'identique sur le Client (hitflash, knockback, destruction).
  - **Ennemis & Boss (`Health.team2`)** : position, vélocité (`vx`/`vy`), PV, invincibilité, orientation et **animations Spine exactes** synchronisées à 20 Hz.
  - **Projectiles (`Projectile.Projectiles`)** : tirs d'ennemis, patterns de boss et projectiles de joueurs suivis par ID unique à 20 Hz (création, trajectoire, destruction 1:1).
  - **Éléments destructibles (`Health.neutralTeam`)** : arbres, rochers, buissons, herbes, jarres, caisses et tas d'os synchronisés sur les dégâts et la destruction.
  - **Loot & Objets au sol (`InventoryItem.Spawn` / `PickUp.PickMeUp`)** : pièces, cœurs, bois, pierre, viande, os, âmes — l'Hôte est 100 % autoritatif (plus aucun objet fantôme ou manquant).
  - **Base du Culte** : adeptes (`Follower.Followers` — positions, états et animations Spine à 10 Hz), Foi du culte (`CultFaithManager`), bâtiments (`StructureManager` — ajout, suppression, déplacement et amélioration en temps réel via MessagePack) et inventaire partagé.
  - **Progression & Monde** : transitions de scènes (`MMTransition.Play`), génération déterministe des donjons (`BiomeGenerator.Seed`), changements de salles (`BiomeGenerator.ChangeRoom`), ouverture des portes (`RoomLockController`), interactions (`Interactor.Interact` — coffres, autels, podiums, cultures), dialogues (`MMConversation`) et carte de croisade (`MapManager.EnterNode`).

## Installation

### Sur votre PC (déjà installé)
BepInEx 5.4.23.6 et le plugin compilé sont déjà déployés dans :
- `d:\steam\steamapps\common\Cult of the Lamb\BepInEx\plugins\COTLOnlineCoop\COTLOnlineCoop.dll`

### Sur le PC de votre ami
Copiez simplement les éléments suivants dans son dossier `Cult of the Lamb` (à côté de `Cult Of The Lamb.exe`) :
- `BepInEx/` (contenant `config/BepInEx.cfg` et `plugins/COTLOnlineCoop/COTLOnlineCoop.dll`)
- `winhttp.dll`
- `doorstop_config.ini`

## Utilisation en jeu

1. Lancez *Cult of the Lamb*. Un petit bandeau discret **`Co-op En Ligne [F8]`** apparaît en haut à gauche.
2. Appuyez sur **`F8`** pour ouvrir/fermer le menu multijoueur (touche configurable dans `BepInEx/config/com.cotl.onlinecoop.cfg`).
3. **Option 1 — Steam P2P (recommandé, aucune ouverture de port) :**
   - **Hôte** : chargez votre sauvegarde (ou depuis le menu), cliquez sur **Créer un Lobby Steam P2P**, puis **Inviter un ami Steam** (ou copiez l'ID du Lobby).
   - **Client** : acceptez l'invitation Steam dans l'overlay ou collez l'ID du Lobby et cliquez sur **Rejoindre le Lobby Steam**.
4. **Option 2 — IP Directe / LAN (ou Radmin / Hamachi / Tailscale) :**
   - **Hôte** : sélectionnez l'onglet **IP Directe / LAN**, choisissez un port (défaut `7777`) et cliquez sur **Héberger**.
   - **Client** : entrez `IP:7777` (ex. `127.0.0.1:7777` en local) et cliquez sur **Rejoindre**.

## Recompiler le mod

```powershell
dotnet build COTLOnlineCoop.csproj -c Release
```
Le fichier `.csproj` copie automatiquement la DLL compilée dans `BepInEx\plugins\COTLOnlineCoop\`.

## Désinstallation

Pour revenir au jeu 100 % vanilla, supprimez simplement `winhttp.dll`, `doorstop_config.ini` et le dossier `BepInEx/` du dossier du jeu (aucun fichier original du jeu n'a été modifié).
