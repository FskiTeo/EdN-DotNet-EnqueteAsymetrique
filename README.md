# EnqueteAsymetrique

Jeu d'enquête asynchrone et asymétrique à informations cloisonnées, construit avec **.NET 10**, **ASP.NET Core SignalR**, **Blazor WebAssembly** et **Keycloak 26.1**.

Chaque joueur dispose d'un rôle et d'un niveau d'habilitation distincts (`enqueteur`, `analyste`, `agent_double`, `maitre_du_jeu`) déterminant les cibles qu'il peut inspecter, les indices qu'il reçoit en temps réel et les actions possibles jusqu'à la délibération finale.

---

## Architecture et structure du dépôt

```text
EnqueteAsymetrique/
├── Enquete.Shared/              # Contrats partagés (enums, DTOs, IEnqueteHub, IEnqueteClient)
├── Enquete.Server/              # API ASP.NET Core .NET 10, Hub SignalR (/hubs/enquete), moteur en mémoire, scénarios JSON
├── Enquete.Client/              # Client Blazor WebAssembly .NET 10, OIDC Keycloak (PKCE), client SignalR
├── Enquete.Tests/               # Tests unitaires xUnit et tests d'intégration WebApplicationFactory
├── infra/
│   ├── keycloak/
│   │   ├── realm-enquete.json          # Provisioning local/CI (comptes de test dev)
│   │   └── realm-enquete.coolify.json  # Provisioning Coolify (identifiants & domaine injectés par env)
│   ├── nginx/
│   │   └── default.conf         # Configuration Nginx pour servir Blazor WASM (SPA, WASM MIME, headers, /health)
│   └── ci/
│       └── verify-keycloak-signalr.py
├── .github/workflows/ci.yml     # Pipeline CI (build, tests unitaires/intégration, test E2E Keycloak + SignalR)
├── Dockerfile.server            # Image multi-stage pour Enquete.Server
├── Dockerfile.client            # Image multi-stage (SDK .NET 10 + nginx:1.27-alpine) pour Enquete.Client
├── docker-compose.yml           # Orchestration locale complète (keycloak + server + client)
├── docker-compose.coolify.yml   # Orchestration Coolify (Traefik, SERVICE_URL_*, secrets auto-générés)
└── EnqueteAsymetrique.slnx
```

---

## Prérequis

- **Docker** et **Docker Compose** (pour la démo conteneurisée ou Keycloak en local)
- **SDK .NET 10** (uniquement requis pour compiler, lancer hors conteneur ou exécuter la suite de tests localement)

---

## Lancement rapide en démo conteneurisée

Démarrez l'ensemble de la stack (`keycloak`, `server`, `client`) depuis la racine du dépôt :

```bash
docker compose up --build
```

Une fois les healthchecks au vert, les services sont accessibles aux URLs suivantes :

| Service | URL | Détails |
| --- | --- | --- |
| **Client Blazor WASM** | `http://localhost:5062` | Interface joueur servie par Nginx (`/health` disponible) |
| **API / Hub SignalR** | `http://localhost:5244/health` | Endpoint de santé HTTP ; Hub SignalR sur `/hubs/enquete` |
| **Keycloak** | `http://localhost:8080` | Realm `enquete` importé automatiquement au démarrage |

Pour arrêter et nettoyer les conteneurs :

```bash
docker compose down
```

---

## Déploiement sur Coolify

Utilisez `docker-compose.coolify.yml` (mode **Docker Compose** depuis ce dépôt Git). Aucun mot de passe de test n'est utilisé : les identifiants admin et joueurs sont injectés par variables d'environnement via `infra/keycloak/realm-enquete.coolify.json`.

1. **Domaines (Configuration → Services dans Coolify)** — avec le port interne pour le routage Traefik (Coolify injecte les `SERVICE_URL_*` sans le port) :
   - `keycloak` → `https://auth.example.com:8080`
   - `server` → `https://api.example.com:5244`
   - `client` → `https://enquete.example.com:80`
2. **Variables d'environnement** :
   - Coolify génère automatiquement `SERVICE_USER_KEYCLOAK`, `SERVICE_PASSWORD_KEYCLOAK` et les mots de passe des 4 comptes (`SERVICE_PASSWORD_MJ`, `SERVICE_PASSWORD_ENQUETEUR`, `SERVICE_PASSWORD_ANALYSTE`, `SERVICE_PASSWORD_AGENTDOUBLE`).
   - Optionnel : personnalisez `MJ_USERNAME`, `ENQUETEUR_USERNAME`, `ANALYSTE_USERNAME`, `AGENTDOUBLE_USERNAME` avant le premier déploiement.
   - `appsettings.json` (client Blazor) et les `redirectUris` / `webOrigins` Keycloak sont générés automatiquement depuis les domaines Coolify (`SERVICE_URL_*`).

> **Note :** `--import-realm` n'importe le realm `enquete` qu'au **premier démarrage** (quand le volume `keycloak-data` est vide). Définissez ou vérifiez vos variables avant le premier déploiement.

---

## Lancement en développement local

1. Démarrer uniquement Keycloak :

   ```bash
   docker compose up -d keycloak
   ```

2. Lancer le serveur SignalR :

   ```bash
   dotnet run --project Enquete.Server
   ```

3. Lancer le client Blazor WebAssembly (dans un autre terminal) :

   ```bash
   dotnet run --project Enquete.Client
   ```

4. Exécuter les tests :

   ```bash
   dotnet test EnqueteAsymetrique.slnx
   ```

---

## Comptes de test Keycloak (`realm: enquete`)

> **Avertissement :** Ces identifiants et mots de passe sont **exclusivement destinés au développement et à la démonstration locale**. Ne les utilisez jamais dans un environnement exposé ou en production.

| Utilisateur | Mot de passe | Rôle (`realm_access.roles`) | Habilitation (`habilitation`) |
| --- | --- | --- | --- |
| `mj1` | `MaitreDuJeu123!` | `maitre_du_jeu` | `3` (`TopSecret`) |
| `enqueteur1` | `Enqueteur123!` | `enqueteur` | `1` (`Confidentiel`) |
| `analyste1` | `Analyste123!` | `analyste` | `2` (`Secret`) |
| `agentdouble1` | `AgentDouble123!` | `agent_double` | `2` (`Secret`) |

Administration Keycloak locale (`http://localhost:8080`) : `admin` / `admin` (surchargeable via les variables d'environnement `KEYCLOAK_ADMIN` et `KEYCLOAK_ADMIN_PASSWORD`).

---

## Scénarios jouables

Les scénarios sont chargés depuis `Enquete.Server/Scenarios/*.json` :

| Scénario | Identifiant (`scenarioId`) | Joueurs | Durée totale des phases | Usage conseillé |
| --- | --- | --- | --- | --- |
| **Protocole Éclipse** | `protocole-eclipse` | 3–4 | **6 min 30 s** (Briefing 45 s, Enquête 270 s, Délibération 75 s) | Idéal pour une démo rapide |
| **Opération Verre Brisé** | `operation-verre-brise` | 3–4 | **13 min 30 s** (Briefing 90 s, Enquête 600 s, Délibération 120 s) | Partie complète |

---

## Guide de prise en main / démo multi-joueurs

1. Ouvrez **3 à 4 fenêtres de navigation privée** sur `http://localhost:5062` (une fenêtre par joueur afin d'isoler les sessions OIDC).
2. Authentifiez chaque fenêtre avec un compte distinct (`mj1`, `enqueteur1`, `analyste1`, et optionnellement `agentdouble1`).
3. *(Optionnel)* Rendez-vous sur `/diagnostic` pour vérifier la validité du jeton JWT, les claims (`realm_access.roles`, `habilitation`) et la connexion au Hub SignalR.
4. Sur `/lobby`, créez une session avec `mj1` (par exemple sur `protocole-eclipse`), rejoignez-la depuis les autres fenêtres, puis démarrez la partie.
5. Chaque joueur est redirigé vers `/game/{sessionId}` et ne reçoit que les informations autorisées par son rôle et son habilitation (inspections, transmissions cloisonnées, sabotages pour l'agent double).
6. À l'issue de la délibération et de l'accusation finale, consultez le récapitulatif complet sur `/game/{sessionId}/debriefing`.

---

## Sécurité et CI

- **Authentification & autorisation** : OIDC Authorization Code + PKCE côté Blazor (`enquete-client`), validation JWT Bearer côté ASP.NET Core (`audience: enquete-server`), filtres Hub SignalR et cloisonnement des diffusions via groupes SignalR (`session:*`, `role:*`, `hab:*`).
- **Nginx (client)** : en-têtes `X-Content-Type-Options: nosniff`, `X-Frame-Options: SAMEORIGIN`, `Referrer-Policy: strict-origin-when-cross-origin`, type MIME `application/wasm` explicite et `Cache-Control: no-store` sur `/appsettings.json`.
- **Pipeline CI (`.github/workflows/ci.yml`)** : déclenché sur `push` et `pull_request` vers `main` :
  - Job `build-and-test` : `dotnet restore`, `dotnet build --no-restore`, `dotnet test --no-build`.
  - Job `keycloak-signalr-integration` : démarrage du conteneur `keycloak`, démarrage de `Enquete.Server`, puis exécution de `infra/ci/verify-keycloak-signalr.py` pour valider l'émission de JWT Keycloak et la connexion SignalR.
