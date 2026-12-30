# Module Projects

## Responsabilité

Gère les projets et leurs relations avec dépôts, serveurs et pipelines.

## Points d’entrée

- API ou consommateur principal : `ProjectsController.cs`.
- Enregistrement DI : `ProjectsModuleExtensions.cs`.
- Le créateur d'un projet le suit dès sa création (`ProjectService.CreateProjectAsync`, recette
  R2-034), pour que les notifications du projet aient au moins un destinataire.
- Supprimer un projet supprime tout ce qui lui appartient (`ProjectDeletionService`, recette R2-122) :
  pipelines et exécutions (tâches, journaux, approbations, artefacts et leurs fichiers), environnements,
  applications supervisées et leur télémétrie, serveurs du projet (le lien seulement, jamais
  l'enregistrement du serveur), coffres, bibliothèques, connexions de service, flux de paquets, ports,
  abonnements, releases, analyses et dépôts Git. Une seule transaction, les grandes tables par lots ;
  refus (409) tant qu'une exécution du projet n'est pas terminée. `GET /api/projects/{id}/deletion-preview`
  compte ce qui partirait, et l'entrée d'audit reprend ces comptes.
- Ce que le projet a déployé sur ses serveurs part aussi, en premier (recette R-97,
  [ADR-058](../../../../docs/adr/ADR-058-project-deletion-removes-server-resources.md)). Le plan est lu dans les
  bibliothèques (`ProjectServerCleanupPlanner`). Les agents découvrent puis suppriment, avec les opérations
  `ProjectResourcesDiscover` et `ProjectResourcesRemove` (`ProjectServerCleanupService`), via
  `POST /api/projects/{id}/deletion/discovery`, `GET .../deletion/tasks` et `POST .../deletion/cleanup`.
  `DELETE /api/projects/{id}?serverTaskIds=...&force=` refuse (409) tant que ces tâches ne prouvent pas tout
  supprimé, sauf choix explicite de forcer, que l'audit consigne.
- Branche par défaut (recette R-31) : l'assistant de pipelines écrit la branche choisie dans `Project.DefaultBranch`, en plus du
  `source_branch:` des pipelines, via `PUT /api/projects/{id}/default-branch` (`ProjectService.SetDefaultBranchAsync`, droit
  Écriture sur le projet), appelé après la création des pipelines ; un refus annule les pipelines créés.
- « Conservation des données » (PLAN-013 lot 4) : profil Léger, Standard ou Complet et valeurs propres
  (`ProjectDataRetentionService`, `GET/PUT /api/projects/{id}/data-retention`), lues par les purges de la
  télémétrie, des journaux et du détail d'analyse et par la configuration de la clé d'ingestion.
- Budget de stockage (PLAN-013 lot 5) : `ProjectStorageBudgetService` estime l'usage de chaque projet,
  alerte à 80 % et purge d'abord le détail le plus ancien au-delà du budget ; `GET /api/data-storage/projects`.
- « Récupérer la place » (PLAN-013 lot 6) : `VACUUM FULL` d'une table purgée à la demande d'un administrateur
  (`ReclaimSpaceService`, `GET/POST /api/data-storage/reclaim`, `DELETE .../reclaim/{id}` pour retirer une demande
  en attente), mesuré et journalisé. D22-S4 : chaque demande
  entre dans une file enregistrée (ligne `ReclaimSpace:Tasks` de `AppSettings`, écrite sous verrou de base) ;
  `ReclaimSpaceQueueWorker`, sur le backend leader, les exécute une à une avec `ReclaimSpaceRunner`, hors pipelines.
  Pendant une réécriture, `PurgedTablesGate` (verrou de base, les deux couleurs) écarte les lectures des tables
  purgées : le rapport sert les derniers chiffres calculés avec leur date et la purge de budget passe son tour.
- État des projets en lecture seule pour les appelants externes (serveur MCP avec un jeton d'accès personnel en
  lecture seule) : `GET /api/projects/status` et `GET /api/projects/{id}/status` (`ProjectStatusController`,
  `ProjectStatusService`, `ProjectStatusRepository`), filtrés par le droit Lecture sur le projet, 404 sans dire si le
  projet existe. Contrat : [project-status-api.md](../../../../docs/contracts/project-status-api.md).
- Version d'une bibliothèque (VER-27) : `Project.NuGetPackageId` (`PUT /api/Projects/{id}/nuget-package`,
  `ProjectNuGetPackageService`). La dernière version stable que nuget.org liste est lue à l'enregistrement puis chaque heure
  (`ProjectNuGetPackageWorker`, backend leader) et stockée sur le projet ; les pages ne lisent que la base. Sans réponse
  de nuget.org, ou s'il ne dit pas encore si une version plus récente est listée (404 de sa fiche), ou au-delà de 30 s
  pour toute la lecture, la version lue avant reste avec sa date. Une version retirée de la liste de nuget.org est ignorée
  (`ResolveLatestListedNuGetAsync`), et une réponse n'est stockée que si le projet nomme encore le paquet lu. Un renommage de
  projet renomme, dans la même transaction, les applications supervisées qui portaient son nom ; l'audit nomme chacune.
- Les interfaces `I*` définissent les contrats du module; les services portent la logique et les repositories l’accès persistant lorsqu’il existe.

## Limites

Les contrôleurs restent minces et délèguent aux services. Les échanges inter-modules passent par les interfaces publiques et les DTOs de `Aetheus.Shared`; aucun autre module ne doit accéder directement aux détails de persistance de ce dossier.
