# Instructies voor agents

## Een nieuwe versie uitbrengen

Bij elke release van de Home Assistant-app of de integratie:

- Verhoog `version` in `custom_components/augora/manifest.json` en in `ha-app/config.yaml`. Beide krijgen hetzelfde versienummer.
- Zet een sectie `## <versie>` bovenaan `ha-app/CHANGELOG.md`, met wat er veranderd is.

Na de push naar `main` gebeurt de rest vanzelf:

- **App**: de workflow `Home Assistant app` (`.github/workflows/ha-app.yml`) bouwt het image met de versie uit `ha-app/config.yaml` als tag. Home Assistant biedt een update aan zodra die versie hoger is, en toont `ha-app/CHANGELOG.md` als changelog. Zonder hogere versie komt er geen update.
- **Integratie**: de workflow `Release` (`.github/workflows/release.yml`) maakt een GitHub-release met die versie als tag en die sectie als release notes. Daaruit halen HACS en de Marketplace het versienummer en de changelog; zonder release tonen ze alleen een commit-hash. Kloppen de twee versies niet of ontbreekt de sectie, dan stopt de workflow met een fout en komt er geen release.
