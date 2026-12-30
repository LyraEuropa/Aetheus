# Module Cron

## Responsabilité

Gère l’inventaire et les opérations de tâches cron sur les serveurs.

## Points d’entrée

- API ou consommateur principal : `CronController.cs`.
- Enregistrement DI : `CronModuleExtensions.cs`.
- Les interfaces `I*` définissent les contrats du module; les services portent la logique et les repositories l’accès persistant lorsqu’il existe.

## Droits

- Lire les tâches : `Permission.Read` sur le serveur.
- Enregistrer une tâche (création et modification) : `Permission.Admin` sur le serveur, car elle porte une commande libre (F-15, A1206-1).
- Supprimer une tâche : `Permission.Write`, car aucune commande n’est portée.
- `OperationKindPermissions` applique les mêmes droits à `POST /api/tasks/operation`.

## Limites

Les contrôleurs restent minces et délèguent aux services. Les échanges inter-modules passent par les interfaces publiques et les DTOs de `Aetheus.Shared`; aucun autre module ne doit accéder directement aux détails de persistance de ce dossier.
