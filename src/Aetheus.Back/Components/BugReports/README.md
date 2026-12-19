# Module BugReports

## Responsabilité

Reçoit les rapports de bug envoyés par les applications de chaque projet (clé d'ingestion par projet), les range par projet et les expose aux administrateurs du projet (liste, détail, capture, statut ouvert ou clos).

## Points d'entrée

- Ingestion : `BugReportIngestController.cs` (`POST api/bug-reports`, schéma d'authentification `BugReportKeyAuthenticationHandler.cs`, lecture en flux `BugReportUploadReader.cs`).
- Administration : `BugReportKeysController.cs` (clés) et `BugReportsController.cs` (boîte de réception).
- Enregistrement DI : `BugReportsModuleExtensions.cs`.
- Contrat de l'API : `docs/contracts/bug-report-api.md`.

## Limites

Les contrôleurs restent minces et délèguent aux services. Les clés ne sont stockées que sous forme de hachage à clé (`TokenHashPurpose.BugReportKey`). Les captures sont des fichiers du volume d'artefacts (`bug-reports/{projectId}`), supprimés avec le projet. Aucun autre module ne doit accéder aux détails de persistance de ce dossier.
