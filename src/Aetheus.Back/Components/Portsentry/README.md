# Module Portsentry

## Responsabilité

Expose l’état et les opérations Portsentry autorisées sur un serveur.

## Points d’entrée

- API ou consommateur principal : `PortsentryController.cs`.
- Enregistrement DI : `PortsentryModuleExtensions.cs`.
- Les interfaces `I*` définissent les contrats du module; les services portent la logique et les repositories l’accès persistant lorsqu’il existe.

## Liste blanche : enregistrée, pas appliquée (A1206-8)

`PortsentryService` range la liste en base et rien ne l'envoie au serveur ; l'écran le dit. L'agent ne peut pas l'écrire
avec ses droits actuels : sa règle sudoers (`deploy/agent-host-config/portsentry/sudoers.d/aetheus-portsentry`) n'ouvre
que `unblock-ip` et `portsentry-setup`, et aucun des deux n'écrit `/etc/portsentry/portsentry.ignore.static`. Il manque :

- un assistant root qui valide chaque adresse, écrit ce fichier et redémarre PortSentry, avec sa règle sudoers ;
- une opération typée qui lui envoie la liste entière, et l'état appliqué remonté par l'agent ;
- la mise à jour de l'agent et le passage de l'installeur sur chaque serveur.

## Limites

Les contrôleurs restent minces et délèguent aux services. Les échanges inter-modules passent par les interfaces publiques et les DTOs de `Aetheus.Shared`; aucun autre module ne doit accéder directement aux détails de persistance de ce dossier.
