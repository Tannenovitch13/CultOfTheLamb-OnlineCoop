# Cult of the Lamb — Co-op En Ligne (`COTLOnlineCoop` v2.0.0)

Mod multijoueur en ligne pour **Cult of the Lamb** (BepInEx 5 + Harmony) qui réutilise la mécanique de co-op local existante du jeu (**Agneau + Chèvre** via `CoopManager`).

## Fonctionnalités principales

- **2 modes de connexion réseau** :
  - **Steam P2P** : créez un lobby Steam et invitez vos amis via l'overlay Steam (aucune ouverture de port requise).
  - **IP Directe / LAN** : connexion TCP faible latence (`TCP_NODELAY`) sur IP:Port (idéal LAN / Radmin / Hamachi / Tailscale).
- **Contrôles natifs pour les 2 joueurs** :
  - L'Hôte joue l'**Agneau**, le Client joue la **Chèvre** avec son propre **clavier/souris** ou sa **manette** (y compris visée souris simultanée pour les deux joueurs).
  - Les sauvegardes locales du Client sont protégées (ne sont jamais écrasées).
- **Synchronisation autoritative complète (v2.0.0)** :
  - **Joueurs** : positions, animations Spine + orientation, tous les cœurs, ferveur, armes, malédictions, reliques, KO & réanimations.
  - **Combat & Dégâts** : attaques de mêlée, malédictions, reliques, dégâts & morts sur ennemis, joueurs et éléments destructibles (arbres, rochers, buissons, jarres, caisses).
  - **Ennemis & Boss** : position, vélocité, PV, invincibilité et animations Spine synchronisées à 20 Hz.
  - **Projectiles** : tirs d'ennemis, patterns de boss et malédictions synchronisés 1:1 à 20 Hz.
  - **Loot & Objets au sol** : apparition et ramassage 100 % autoritatifs côté Hôte.
  - **Base du Culte & Monde** : adeptes (positions + animations), Foi du culte, structures (ajout/suppression/déplacement/amélioration), inventaire, scènes, donjons déterministes (même seed), changements de salles, interactions (coffres, autels, podiums), dialogues et carte de croisade.

## Installation rapide

1. Téléchargez **`COTLOnlineCoop-v2.0.0-Complete-WithBepInEx.zip`** (ou `COTLOnlineCoop-v2.0.0-ModOnly.zip` si vous avez déjà BepInEx 5).
2. Extrayez le contenu directement dans le dossier du jeu (`...\steamapps\common\Cult of the Lamb\`, à côté de `Cult Of The Lamb.exe`).
3. Lancez le jeu et appuyez sur **`F8`** pour ouvrir le menu Co-op En Ligne.
