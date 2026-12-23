# Follow User

Suis automatiquement quelqu'un en vocale sur Discord : dès que la personne change de salon vocal, tu la rejoins. Si elle quitte, tu restes où tu es.

Pour le nouveau client Discord natif « Phoenix », sous Windows. Le programme ne modifie aucun fichier de Discord : il passe par ses fonctions officielles, l'API locale (RPC) pour te déplacer et une commande d'application pour le clic droit.

> ⚠️ Projet non officiel, sans lien avec Discord.

## Télécharger

Prends `FollowUserPhoenix.exe` dans l'onglet **Releases**, ou compile-le toi-même (voir plus bas). Il n'est pas signé : Windows peut afficher un avertissement au premier lancement.

## Installation (une seule fois)

Il faut une application Discord à toi, gratuite.

1. Lance `FollowUserPhoenix.exe`, clique sur **Ouvrir le portail**, puis **New Application**.
2. Page **Bot** : **Reset Token**, colle le token dans le programme.
3. Page **OAuth2** : ajoute le redirect `http://localhost` et enregistre. Puis **Reset Secret**, et colle le secret dans le programme.
4. Clique sur **Connecter** et accepte la demande qui s'affiche dans Discord.
5. *(Facultatif, pour le clic droit)* Clique sur **Activer le menu clic droit**, autorise l'application **avec le même compte que dans Discord**, puis redémarre Discord.

Crée l'application **avec le compte que tu utilises dans Discord** : Discord ne donne l'accès RPC qu'au propriétaire de l'application et à ses testeurs. Pour un autre compte, ajoute-le dans **App Testers** sur le portail et accepte l'invitation reçue par e-mail.

Le token et le secret sont enregistrés chiffrés avec ton compte Windows, dans `%APPDATA%\FollowUser\config.bin`. Ne les partage jamais.

## Utilisation

- **Dans la fenêtre :** choisis le serveur, puis la personne parmi ceux en vocale (ou colle son identifiant), et clique sur **Suivre**.
- **Au clic droit :** **Applications > Follow user**. Refais-le pour arrêter.
- Seul le propriétaire du compte connecté peut se faire déplacer : si quelqu'un d'autre ajoute ton application, sa commande est refusée.
- Le programme se reconnecte tout seul si Discord ou Internet coupe.

## Problèmes courants

| Message ou symptôme | Solution |
|---|---|
| `invalid_scope` / « Discord refuse la permission rpc » | L'application appartient à un autre compte que celui ouvert dans Discord. Recrée-la avec le bon compte, ou ajoute ce compte dans **App Testers**. |
| « Aucune commande n'est disponible » dans Applications | Clique sur **Activer le menu clic droit**, autorise, puis redémarre Discord. |
| « Le token du bot est incorrect » | Refais **Reset Token** et colle le nouveau token dans **Réglages**. |
| « Follow User est déjà ouvert » | Ferme l'autre fenêtre du programme. |

## Compiler

Aucune installation nécessaire : Windows contient déjà le compilateur C# (.NET Framework 4).

```bat
build.cmd
```

L'exécutable arrive dans `bin\`, puis les tests se lancent. Ils simulent Discord (API locale, API web et gateway) pour vérifier le suivi, les reconnexions et les erreurs, sans toucher à ton vrai Discord.

## Fichiers

| Fichier | Rôle |
|---|---|
| `FollowUserPhoenix.cs` | Le programme |
| `FollowUserPhoenix.Test.cs` | Tests avec un faux Discord |
| `build.cmd` | Compilation et tests |
