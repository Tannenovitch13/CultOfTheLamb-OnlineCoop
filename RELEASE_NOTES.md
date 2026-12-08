# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.5.0)

Ajout de l'**Auto-Discovery de salons** côté Client (Steam Amis + LAN / VPN) avec connexion en **1 clic** et option **Auto-Join** !

## Nouveautés de `v2.5.0`

### 1. Auto-Discovery automatique des salons (Client)
- **LAN & VPN (Radmin VPN, Hamachi, Wi-Fi/Ethernet local)** :
  - L'Hôte diffuse automatiquement sa partie en UDP (`port 17778`) sur tous les sous-réseaux locaux & VPN actifs (`NetworkHelper.GetBroadcastEndpoints`) et répond instantanément aux sondes clients (`COTLCOOP_PROBE`).
  - Plus besoin de recopier l'adresse IP ou le port : le salon apparaît automatiquement avec le nom de l'hôte, la scène actuelle, la version du mod et l'état (`Ouvert` / `Complet 2/2`).
- **Steam P2P (Amis)** :
  - Détecte automatiquement les amis Steam en jeu ayant un lobby `COTLOnlineCoop` actif (`SteamFriends.GetFriendGamePlayed` + `RequestLobbyData`), avec mise à jour en direct de la scène et du statut complet/ouvert.

### 2. Rejoindre en 1 clic + Auto-Join dans le menu `F8`
- **Encart « Salons détectés (Auto-Discovery) »** directement dans le menu `F8` (avec bouton **Actualiser** et bouton vert **Rejoindre** en 1 clic, qui sélectionne automatiquement le bon transport Steam ou IP/LAN).
- **Option « Rejoindre automatiquement le 1er salon ouvert (Auto-Join) »** : le Client peut l'activer en attendant son ami ; dès que le salon de l'Hôte apparaît, la connexion se lance toute seule.
- **Indicateur discret en haut à gauche** : affiche `| 1 salon détecté !` sur le bandeau HUD même quand le menu `F8` est fermé.

## Mise à jour

- **Auto-Updater actif** : si vous êtes en `v2.1.0+`, la `v2.5.0` se télécharge et s'installe automatiquement au lancement (puis relancez le jeu).
- **Installation manuelle** : extrayez **`COTLOnlineCoop-v2.5.0-Complete-WithBepInEx.zip`** (ou **`ModOnly.zip`**) dans `...\steamapps\common\Cult of the Lamb\`.
