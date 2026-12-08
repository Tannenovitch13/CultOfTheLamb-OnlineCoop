# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.1.0)

## Nouveauté v2.1.0 — Auto-Updater GitHub intégré !

- **Vérification automatique au lancement** : le mod interroge automatiquement les Releases GitHub (`Tannenovitch13/CultOfTheLamb-OnlineCoop`) en arrière-plan au démarrage du jeu.
- **Téléchargement & installation automatiques** : dès qu'une nouvelle version sort, le mod télécharge l'archive `ModOnly.zip`, vérifie la DLL, remplace proprement l'ancienne version (renommée en `.old` puis nettoyée au redémarrage suivant) et affiche une notification dans le bandeau en haut à gauche et dans le menu `F8` avec un bouton **Quitter pour appliquer**.
- **Contrôles manuels dans le menu `F8`** : case à cocher **Auto-install**, bouton **Vérifier MAJ**, bouton **Installer** et raccourci **GitHub** (également configurable dans `BepInEx/config/com.cotl.onlinecoop.cfg`).

## Inclus depuis v2.0.1

- **Détection automatique des vraies adresses IP** (Internet/Publique + ouverture automatique du port TCP `7777` via **UPnP**, IP **VPN** Tailscale/Radmin/Hamachi/ZeroTier, et IP **LAN**).
- **Steam P2P** (invitations d'amis via l'overlay Steam, aucune ouverture de port requise).
- **Synchronisation autoritative complète** : joueurs (Agneau + Chèvre, clavier/souris ou manette pour les 2), attaques/malédictions/reliques, dégâts & destructibles, ennemis & boss (positions + animations Spine), projectiles, loot/pickups, adeptes, Foi, structures, interactions, dialogues, donjons déterministes (même seed) et carte de croisade.

## Installation rapide

1. Téléchargez **`COTLOnlineCoop-v2.1.0-Complete-WithBepInEx.zip`** (ou `COTLOnlineCoop-v2.1.0-ModOnly.zip` si vous avez déjà BepInEx 5).
2. Extrayez dans le dossier du jeu (`...\steamapps\common\Cult of the Lamb\`).
3. Lancez le jeu et appuyez sur **`F8`**. Les futures mises à jour se feront ensuite automatiquement !
