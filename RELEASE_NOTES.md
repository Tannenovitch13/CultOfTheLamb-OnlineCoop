# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.0.1)

## Correctifs v2.0.1 (Mode IP Directe / LAN / VPN)

- **Fini l'adresse `0.0.0.0:7777` !** Le menu `F8` détecte et affiche désormais automatiquement toutes vos vraies adresses joignables avec un bouton **Copier** pour chacune :
  - **IP Internet (Publique)** + **ouverture automatique du port TCP via UPnP** sur la box/routeur.
  - **IP LAN (Wi-Fi / Ethernet)** (ex. `192.168.x.x:7777`).
  - **IP VPN** (détection automatique de **Tailscale**, **Radmin VPN**, **Hamachi**, **ZeroTier**, **WireGuard**).
- Correction du client TCP (`0.0.0.0` / `localhost` redirigés vers `127.0.0.1`, nettoyage des copier-coller, `ReuseAddress` sur le serveur TCP, messages d'erreur réseau explicites).
- Suppression des messages `[Réseau] Déconnecté` en double dans les logs.

## Fonctionnalités incluses (v2.0)

- **Steam P2P** (invitations d'amis via l'overlay Steam, aucune ouverture de port requise) & **IP Directe / LAN / VPN**.
- **Synchronisation autoritative complète** : joueurs (Agneau + Chèvre, clavier/souris ou manette pour les 2), attaques/malédictions/reliques, dégâts & destructibles, ennemis & boss (positions + animations Spine), projectiles, loot/pickups, adeptes, Foi, structures, interactions, dialogues, donjons déterministes (même seed) et carte de croisade.

## Installation rapide

1. Téléchargez **`COTLOnlineCoop-v2.0.1-Complete-WithBepInEx.zip`** (ou `COTLOnlineCoop-v2.0.1-ModOnly.zip` si vous avez déjà BepInEx 5).
2. Extrayez dans le dossier du jeu (`...\steamapps\common\Cult of the Lamb\`).
3. Lancez le jeu et appuyez sur **`F8`**.
