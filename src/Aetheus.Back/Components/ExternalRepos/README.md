# Module ExternalRepos

## Responsabilité

Synchronise les miroirs de dépôts externes utilisés en lecture et pour les builds.

Un projet a au plus un dépôt externe. Sans dépôt interne, c'est la source du projet. À côté d'un dépôt
interne, c'est une source supplémentaire (recette R-534) : le projet garde sa source, et un pipeline
prend ce miroir pour espace de travail en le nommant dans son YAML (`source: repository:`). HTTPS sans
jeton est une lecture anonyme, pour un dépôt public.

La mécanique du miroir (clone, fetch, identifiants : `ExternalRepoMirrorService`, `CreditedGitRunner`,
`GitCredentialPayload`) vit dans le module Git, que l'orchestrateur peut appeler pour rafraîchir un
miroir juste avant d'épingler le commit d'une exécution (`IExternalMirrorRefresher`). Ce module garde
l'attachement, le détachement et la synchronisation planifiée.

Le rafraîchissement d'un miroir (à la demande, planifié ou avant une exécution), le changement d'adresse, le
détachement, la création et la suppression d'un dépôt passent par `IExternalMirrorGate`, une opération à la fois par projet, et relisent leurs lignes une fois
entrés. Le premier clone, à l'attachement, passe par la porte sans relire ses lignes : il écrit celles que
l'attachement vient de créer. Les autres écritures ne passent pas par la porte : la suppression d'un projet efface
le dossier d'un miroir sans elle ; les écritures du
module Git (branches, tags, branche par défaut, fusion d'une demande, avancement de branche par un pipeline) et son
`gc` de maintenance ne la prennent pas non plus. Seul un `git push` vers un miroir est refusé.

Un dépôt public qui a changé d'adresse se change sur place (`PUT api/external-repos/project/{id}/address`,
`ExternalRepoRepointService`) : le miroir garde son id, donc ses pipelines, ses demandes de fusion et ses règles de branche ;
le nouveau dépôt est cloné à côté, vérifié, puis échangé par renommage (`MirrorSwitch`), et tout revient en place si
l'échange ou l'enregistrement échoue. Un pipeline qui nomme le miroir (`source: repository:`) fait refuser le changement (409)
quand le slug change ou que sa branche manque : sa définition vit dans un dépôt git, hors de la transaction. Un run du projet
en attente ou en cours le fait refuser aussi. Détacher puis rattacher perdrait ces liens et, à côté d'un dépôt
interne, ferait du miroir une source supplémentaire.

Le détachement peut nommer le dépôt hébergé gardé (`?sourceRepositoryId=`, du même projet, 400 sinon) : il devient la source du
projet (`Project.SourceRepositoryId`), lue avant son plus ancien dépôt par tout ce qui n'en nomme aucun. Il retire le lien du projet, le miroir, la connexion et son identifiant dans une seule transaction, puis la copie
sur le disque : un refus de la base laisse tout en place. L'audit garde l'adresse du miroir, sans identifiant. Une copie qui
résiste (fichier ouvert) est journalisée, auditée (`FolderLeftOnDisk`) et dite dans la réponse (200 avec `warning` au lieu de 204).

## Points d’entrée

- API ou consommateur principal : `ExternalReposController.cs`.
- Enregistrement DI : `ExternalReposModuleExtensions.cs`.
- Les interfaces `I*` définissent les contrats du module; les services portent la logique et les repositories l’accès persistant lorsqu’il existe.

## Limites

Les contrôleurs restent minces et délèguent aux services. Les échanges inter-modules passent par les interfaces publiques et les DTOs de `Aetheus.Shared`; aucun autre module ne doit accéder directement aux détails de persistance de ce dossier.
