# Audit initial — finalisation mondiale des frontières

## Référence vérifiée

- `main` vérifiée au 26 novembre 2026 : `e2e2ccae759f9902c1c099434b0ca1a046075a55`.
- La PR #70 (« C4.28 — unifier le raccord #4/#1 dans tous les modes ») est fusionnée sur ce SHA. La PR #71, dédiée à la comparaison mondiale, est ouverte en brouillon et reste non fusionnée.
- Le dépôt contient un outil console .NET 8 / NetTopologySuite 2.6.0 (`tools/CitySelection`) qui exécute maintenant un dépistage mondial expérimental. Il ne contient pas encore de solution moteur Godot/C#.
- La donnée publiée `docs/voronoi-graph.json` contient **9 895 cellules**, **243 territoires**, **238 propriétaires**, **26 561 arêtes** et **3 477 arêtes interpropriétaires**, réparties en **341 couples de territoires propriétaires adjacents**. Le graphe est identique octet pour octet à l’artefact du 14 septembre (SHA-256 `1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7`), dont l’audit donnait 0 cellule vide/invalide et 0 avertissement de couverture.
- La comparaison des snapshots du 5 et du 14 septembre explique l’écart historique de 9 894 à 9 895 cellules : l’unique ville nette ajoutée est **Al-Juwain**, GeoNames `13157454`, Arabie saoudite, 17.53756°N / 42.85038°E, population 3 500. Le quota sélectionné saoudien passe de 105 à 106. Le laboratoire téléchargeait alors `cities500.zip` à la demande et n’a pas conservé les archives : on peut identifier la nouvelle ville sélectionnée, mais pas attribuer l’écart à une ligne précise d’une version GeoNames archivée. La cellule n’est donc pas supprimée pour retrouver l’ancien total.

## Audit C4.24 à C4.28

| Mode encore candidat | Calcul exécuté dans le viewer C4.28 | Paramètres / limite constatée |
|---|---|---|
| Référence 40 | Douglas–Peucker récursif sur les coordonnées longitude/latitude brutes | Tolérance euclidienne de 0,040° ; échelle est-ouest dépendante de la latitude. |
| Référence 85 | Même Douglas–Peucker brut | Tolérance de 0,085° ; même dépendance à la latitude. |
| Angles protégés | Douglas–Peucker métrique, puis ajout d’au plus un point de plus forte déviation par segment | Base 10,5 km ; restauration à partir de 6,3 km. Le code ne détecte pas un angle au sens géométrique : il restaure une déviation maximale. |
| Adaptatif | Douglas–Peucker métrique à 6,5 km, puis simplification de chaque intervalle à 3,8 km | Les points du premier passage deviennent des ancres protégées. |

Les méthodes Renforcé et Droites sont encore visibles dans les contrôles historiques de C4.28. Elles ne sont pas retenues ici comme candidates. Le bouton Fusion de ce viewer est un alias de Renforcé ; il ne constitue pas un cinquième mode de simplification.

La projection métrique locale de C4.28 est une équirectangulaire simplifiée, avec une latitude moyenne unique : `x = longitude × 111 320 × cos(latitude moyenne)`, `y = latitude × 111 320`. Elle convient au petit cas belge-luxembourgeois, mais ne traite pas le monde, les hautes latitudes ou l’antiméridien.

### Vérification numérique BE–LU

Le calcul a été rejoué depuis les fonctions du viewer C4.28 et le JSON de référence du dépôt. Les quatre méthodes produisent **exactement les mêmes coordonnées**, pas seulement le même nombre de sommets.

- Les trois sous-tracés d’entrée ont respectivement 46, 51 et 14 points, soit 111 points avant suppression des deux raccords communs.
- Les quatre sorties ont 3, 3 et 2 points par sous-tracé ; le tracé concaténé contient 6 sommets distincts.
- La longueur des trois sous-tracés simplifiés totalise environ 91,33 km. Le maximum de déviation observé entre les sommets source et la ligne simplifiée est inférieur à 2,97 km.
- La fusion locale retenue place les raccords #4 et #1 au point `[5.88546, 49.64353]`. Les jonctions initiales sont distantes d’environ 4,38 km.
- Les jonctions #1 et #4 proviennent de paires de cellules différentes : `2960316/2960634` côté LU et `2787315/2792442` côté BE. Le viewer les réunit visuellement sans reconstruire les cellules ni démontrer que cette connexion topologique peut être fusionnée dans le graphe de jeu.

La comparaison C4.28 est donc numériquement reproductible sur l’échantillon, mais ne départage pas les quatre candidates. La raison mesurée est que tous les points éliminés restent sous la tolérance la plus stricte ; les autres règles ne réintroduisent aucun point.

## Détection des jonctions et des régressions

Les historiques C4.17–C4.23 ont ajouté des diagnostics par distance, longueur et angle, mais `BoundaryNodeChainLab.cs` exécute encore uniquement la paire BE–LU. Son champ `junctions` est toujours un tableau vide ; les 12 `endpointDiagnostics` exportés sont les 12 extrémités les plus proches de la frontière, pas une détection mondiale exhaustive des jonctions.

C4.28 sélectionne les repères par leur rang dans cette liste locale (#1, #3, #4). Il choisit la jonction fusionnée en prenant l’inflexion la plus intérieure d’un segment de frontière ; à défaut, il prend son milieu curviligne. Il ne vérifie ni la redondance du graphe Voronoï, ni la conservation des adjacences après fusion. Le point est calculé sur la frontière source, sans déplacement systématique vers l’intérieur d’un territoire.

Régression de périmètre identifiée : les vues C4.24–C4.28 restent des tracés superposés à des cellules existantes. Le C# de la PR #71 exécute les quatre simplificateurs sur les chaînes de frontières mondiales, mais ne reconstruit pas encore les cellules après simplification. Il ne s’agit donc pas encore de l’algorithme final ni d’une implémentation intégrée au moteur.

## Contrôle du workflow

Le workflow unique `.github/workflows/city-selection-lab.yml` compile l’outil puis lance C4, les expériences de frontière ou la génération complète selon les fichiers modifiés. Certains parcours non-PR publient ensuite les JSON générés dans `docs/` par commit automatique. Le mode mondial ajouté pour ce chantier est isolé : il ne relance pas GeoNames / la génération de sélection et n’active pas ces étapes de publication. Le résultat est un dépistage expérimental téléchargeable comme artefact de PR.

## Portée de cette première campagne

Le comparateur et le moteur C# de dépistage exécutent les quatre fonctions sur les lignes de frontières partagées déduites des arêtes interpropriétaires du graphe complet, et calculent sommets, longueur, déviation, identité des sorties et durée. Ils ne reconstruisent pas encore les territoires ni les cellules. Par conséquent, les surfaces gagnées/perdues, cellules invalides, trous, chevauchements, perte d’adjacences et conservation des côtes après reconstruction ne sont pas mesurés ; aucune sélection définitive de méthode n’est justifiée à ce stade.

La règle universelle de fusion reste ouverte. Une simple proximité n’autorise pas la fusion. Les candidats proches doivent être comparés avec leurs cellules incidentes et validés par la topologie du graphe reconstruit avant toute fusion expérimentale.

## Résultats de la campagne mondiale exécutée

Run GitHub Actions [**45810382644**](https://github.com/Keryas777/world-conquest/actions/runs/45810382644), commit `e7edbd7e54970aeab6c12da3c228b9c3ec5bdfea` : validation JavaScript, build Release .NET 8, auto-tests synthétiques, campagne mondiale et création de l’artifact de prévisualisation réussis. Le mode ciblé n’a pas régénéré la sélection des villes et n’a rien publié dans `docs/`. L’artifact contient `index.html`, `global-frontier-results.json` et la copie du graphe.

Le graphe contient **9 895 cellules**, **243 territoires**, **238 codes propriétaires**, **26 561 arêtes** et **3 477 arêtes interpropriétaires**. La campagne a traité **341 couples territoriaux**, **3 334 composants linéaires fusionnés**, **70 595 sommets** et **214 310 km** de lignes source. Elle a pris **1,690 s** au total ; le pic mémoire du processus était **383 479 808 octets** (environ 366 MiB) sur le runner GitHub Actions. Les 3 477 arêtes interpropriétaires ont toutes été examinées ; aucune exception d’intersection ni aucun repli de fusion de lignes n’a été compté.

Les longueurs utilisent la distance haversine. Les écarts de sommets sont calculés localement en tenant compte de la latitude, mais restent unidirectionnels sommet-vers-ligne, et non une distance de Hausdorff. Les méthodes Référence 40/85 reproduisent volontairement leurs tolérances historiques en degrés ; leur effet métrique varie donc avec la latitude. Les mesures ne décrivent pas encore l’erreur surfacique ou topologique des cellules.

| Méthode | Sommets après (réduction) | Longueur après (réduction) | Écart moyen / maximum | Composants non simples ou invalides | Temps de simplification |
|---|---:|---:|---:|---:|---:|
| Référence 40 | 11 918 (83,12 %) | 202 526 km (−5,50 %) | 971 m / 4,45 km | 9 | 372 ms |
| Référence 85 | 8 750 (87,61 %) | 194 346 km (−9,32 %) | 1,97 km / 9,43 km | 17 | 156 ms |
| Mode historique « Angles protégés » | 9 460 (86,60 %) | 196 410 km (−8,35 %) | 1,72 km / 16,09 km | 12 | 146 ms |
| Adaptatif | 12 288 (82,59 %) | 203 220 km (−5,18 %) | 903 m / 3,80 km | 7 | 213 ms |

Les nombres de composants non simples/invalides portent sur les lignes de sortie, pas sur les cellules. Aucune variante n’obtient zéro composant non simple/invalide. Les quatre sorties sont exactement identiques par coordonnées sur **32/341** couples ; au moins deux méthodes divergent sur les **309** autres. Par rapport à Référence 40, Référence 85 est identique sur 38 couples, Angles protégés sur 56 et Adaptatif sur 115.

### Extrémités des segments source et jonctions candidates

Le dépistage suit **70 575 extrémités de segments d’intersection source** (les points artificiels à ±180° sont exclus) jusqu’à la ligne simplifiée la plus proche. Ce sont des diagnostics de déplacement de ligne ; ils ne prouvent pas que chaque point est un raccord topologique indispensable. Le pourcentage à moins d’un mètre mesure la conservation de coordonnées d’extrémité, pas la conservation des adjacences des cellules.

| Méthode | Extrémités à ≤1 m | Extrémités à ≤100 m | Déplacement maximal d’une extrémité |
|---|---:|---:|---:|
| Référence 40 | 12 415 / 70 575 (17,59 %) | 17 430 (24,70 %) | 4,45 km |
| Référence 85 | 9 138 / 70 575 (12,95 %) | 12 667 (17,95 %) | 10,92 km |
| Angles protégés | 9 862 / 70 575 (13,97 %) | 13 727 (19,45 %) | 16,08 km |
| Adaptatif | 12 794 / 70 575 (18,13 %) | 17 988 (25,49 %) | 3,83 km |

Le détecteur séparé a repéré **1 002 extrémités d’arêtes internes** à moins de 500 m d’une frontière : 936 transversales, 64 quasi parallèles et 2 courtes transversales. Il a formé **23 paires proches à moins de 5 km** pour examen ; aucune fusion n’est appliquée. Distance, angle et longueur sont calculés dans une projection locale tenant compte de la latitude. Ces seuils sont expérimentaux. Pour BE–LU sur les géométries du graphe, deux rapprochements ressortent à 1,86 km et 4,40 km, avec des cellules incidentes différentes. Les coordonnées des trois variantes Référence 85, Angles protégés et Adaptatif sont identiques sur ce couple, tandis que Référence 40 diffère ; les quatre versions ne sont donc pas équivalentes sur la ligne extraite du graphe, malgré leur égalité exacte dans l’échantillon visuel C4.28.

### Limites et anomalies mondiales

- **319 arêtes sur 3 477** n’ont pas d’intersection linéaire directe entre les frontières des cellules, sur **156 couples**. Les plus fortes concentrations sont SL–SO (13), CA–US (11), RS–XK et TM–UZ (9 chacune), puis BJ–TG (8). Le dépistage n’a pas reconstruit ces morceaux manquants. Cette différence est cohérente avec le générateur qui accepte certaines adjacences par recouvrement de frontières tamponnées à environ un mètre ; il faut établir une source de frontière partagée fiable avant la reconstruction.
- Les plus grands écarts sommet-source/ligne sont Référence 40 sur **MN–RU (4,45 km)**, Référence 85 sur **CF–SS (9,43 km)**, Angles protégés sur **MN–RU (16,09 km)** et Adaptatif sur **IL–PS (3,80 km)**. Le déplacement maximal des extrémités d’intersections source diffère légèrement de ces maxima, car il porte sur un autre ensemble de points.
- Un essai strict préservant toutes les extrémités de chaque pièce source (run **45807827127**) a traité **67 261 pièces de deux sommets** et produit **0 % de réduction** pour les quatre méthodes. Cela montre qu’une simplification utile doit regrouper les chaînes et gérer explicitement le déplacement/raccordement des nœuds ; déplacer les nœuds sans reconstruire et retester le graphe reste dangereux.
- La campagne n’a pas reconstruit de polygones ou cellules. Elle ne calcule pas les surfaces gagnées/perdues, la validité des cellules après reconstruction, les trous, chevauchements, côtes, îles, disparition de territoires, ni la conservation des adjacences et des jonctions multi-pays. Aucun chiffre de ce dépistage ne certifie ces invariants.

### Recommandation technique provisoire

**Adaptatif reste le candidat à tester en premier**, uniquement comme orientation : il a le plus faible écart moyen et maximum parmi les mesures ligne-vers-source, le plus faible nombre de composants non simples/invalides et le meilleur maintien des extrémités dans ce dépistage. Il conserve toutefois seulement 18,13 % des extrémités à moins d’un mètre et ne passe aucun contrôle de reconstruction polygonale. Référence 85 simplifie davantage, mais a les plus fortes pertes de fidélité et le plus de composants non simples/invalides. Le mode historique « Angles protégés » restaure un point de forte déviation ; le code ne détecte pas les angles au sens géométrique.

Cette orientation **ne sélectionne pas l’algorithme définitif**. Avant de choisir, il faut définir une construction commune des frontières partagées, reconstruire cellules et territoires, comparer séparément les surfaces gagnées et perdues, mesurer les adjacences perdues/ajoutées et valider la topologie à l’échelle mondiale. La règle universelle de fusion demeure non définie. Si les déplacements d’extrémités ne peuvent pas être reconnectés sans casser les cellules, l’adaptatif ne doit pas être retenu malgré ses mesures de lignes.

Le viewer unique (`docs/global-frontier-lab.html`) charge le graphe et le JSON générés par le workflow, affiche les cellules de référence, quatre méthodes, frontière source, diagnostics de jonctions et raccourcis vers les couples problématiques. En mode couple, seules les cellules des deux territoires sélectionnés sont dessinées. Le viewer a des commandes de zoom, pincement et déplacement tactile ; le JavaScript passe le contrôle syntaxique CI. Le viewer n’affiche pas encore de cellules reconstruites puisque le moteur ne les produit pas, et Safari iOS réel n’a pas été vérifié.



## Reprise — reconstruction effective des cellules

L’implémentation de cette phase est ajoutée au même mode mondial de la PR #71. Elle utilise les unions des cellules pour former les masques territoriaux, dérive une frontière canonique par paire de territoires géographiques (y compris lorsque le propriétaire politique est identique), polygonise une seule fois le réseau partagé, puis appelle le constructeur de demi-plans Voronoï C# existant pour recalculer les cellules des 9 895 villes. Le graphe diplomatique et les codes géographiques restent distincts. Adaptatif est lancé en premier dans l’interface ; Référence 40 sert de comparaison principale ; les quatre géométries sont produites pour le viewer.

Le contrôle source recalcule les métriques d’aire, de validité, de trous, de frontières et d’adjacence. Les 319 arêtes sans intersection linéaire sont détaillées avec le type d’intersection, la distance minimale en mètres, le recouvrement tamponné approximatif et l’existence d’une frontière territoriale agrégée. Les seuils servent à classer les observations ; ils ne transforment pas une relation tolérée en adjacency géométrique certaine.

La réparation commence par rétablir les frontières sources des paires incidentes à une adjacency modifiée ou à un territoire sans face. Si la reprise locale ne restaure pas le graphe, le mode revient aux frontières sources et signale ce repli. Les cellules sont recalculées à partir des villes, et non obtenues en recoupant les anciens polygones. Les nombres de cellules, territoires, arêtes perdues/créées, surfaces gagnées/perdues, écarts de côte, points-villes et empreintes géométriques sont exportés par méthode.

Le dépistage confirme le cas BE–LU retenu : les paires incidentes `2787315/2792442` côté BE et `2960316/2960634` côté LU se rapprochent à environ **4,40 km**, à comparer au raccord visuel commun retenu `[5.88546, 49.64353]`. Aucune des 23 paires n’est fusionnée par la seule distance. La règle de fusion exige un point commun sur le contour source et la conservation des adjacences après reconstruction ; son application automatique reste à valider.

Le run CI de reconstruction et le test Playwright WebKit mobile n’ont pas encore été exécutés sur ce commit. Les chiffres de reconstruction ne sont donc pas considérés comme réussis avant leur publication par Actions. Le viewer reste celui de la PR ; l’artifact fournit les fichiers de données à tester. GitHub Pages ne fournit pas de prévisualisation isolée à partir d’une PR dans la configuration actuelle, et la production n’est pas publiée par ce workflow.

## Reprise autonome — phase 1.3, optimisation et reprise d’export — 12 décembre 2026

La note antérieure indiquant que le viewer ne montrait pas encore les cellules décrit l’état avant la phase 1.3 ; les couches de reconstruction B et de cellules régénérées sont maintenant présentes dans le viewer existant.

La reprise a été effectuée à partir du HEAD vérifié `b85ba5fe7194f23f757952cda2dceeb4fff4f018` de la PR #71, toujours ouverte, en brouillon et non fusionnée. L’artefact intermédiaire du run `48990384256` (`16624736184`, 20 503 312 octets, SHA-256 `6034e0919aa55a5cce0cdfa9a7bec5996519eb8e42fbadc60c3715500ba01154`) ne contient que le graphe publié, les territoires sérialisés, leur provenance, le HTML et un checkpoint. Il ne contient pas les inventaires complets des villes hors masque ni le graphe cellulaire régénéré. Son checkpoint s’arrête à 9 000/9 895 cellules et précède les compteurs plus récents des logs ; il n’est donc pas traité comme preuve de complétion.

Les optimisations en cours de qualification réutilisent les unions mondiales, métriques par territoire, intersections linéaires d’adjacences et géométries d’intersection positive déjà calculées et auditées par la méthode B. Le viewer ne recalcule plus ces mêmes intersections. Les unions des cellules sont calculées par territoire puis réunies à l’échelle mondiale ; les différences de surface par territoire sont calculées une seule fois ; les géométries d’intersection cellulaire retenues pour les diagnostics sont conservées et réutilisées.

Les checkpoints et sorties sont écrits atomiquement. L’inventaire historique des 373 villes est maintenant persisté avant le calcul de l’inventaire corrigé ; les cellules expérimentales sérialisées sont persistées avant les audits d’adjacence. Le manifeste d’entrée associe les fichiers disponibles au SHA de branche, au SHA du graphe source, à la variante, au seuil d’adjacence et aux empreintes SHA-256. Après une qualification complète, une modification limitée au viewer peut reprendre l’artefact réussi du même worktree PR, repackager le HTML autonome et exécuter les tests mobiles sans relancer la reconstruction C# mondiale. Cette reprise n’utilise ni les données de production ni un déploiement public.

Le viewer de cette PR reçoit un sélecteur explicite « avant », « après », superposition et différences gagnées/perdues, tout en conservant les interrupteurs indépendants de couches. Sa légende distingue les adjacences exactes des relations admises uniquement par tolérance. Les distances utilisent la distance sphérique de Haversine vers le point le plus proche choisi par NTS en longitude/latitude ; des essais de décalage de ±360° traitent l’antiméridien. Aux hautes latitudes, ou quand la géométrie touche la zone de l’antiméridien, les résultats restent signalés comme approximatifs et demandent un contrôle visuel. Ces distances ne justifient aucun déplacement automatique de ville.

Le premier run de vérification, `49004719982` (job `150729476422`), a échoué à la compilation sur `CS0103` : la clé d’un recouvrement cellulaire était utilisée hors de sa portée locale. La qualification n’a donc pas démarré ; l’étape de packaging a aussi échoué parce qu’elle tentait de créer le HTML complet sans manifeste final. L’artefact `16629885738` ne contient que deux fichiers et n’est pas exploitable comme viewer. La clé est maintenant déclarée dans la boucle d’intersection, et le packaging des sorties partielles est évité lorsqu’aucun manifeste complet n’existe.

Les vérifications locales de syntaxe JavaScript, de syntaxe Node, de YAML et `git diff --check` passent. La compilation C#, l’exécution intégrale de la qualification, le packaging final, la validation des métriques et Playwright WebKit mobile restent à confirmer après ce correctif. Aucun chiffre nouveau de qualification n’est déclaré acquis avant ces résultats.

### Suite de la reprise — run `49011686344` et optimisation de couverture

Le run [49011686344](https://github.com/Keryas777/world-conquest/actions/runs/49011686344), sur `0731c54839af917f1ed6e04d24cf061d80296be7`, a compilé le projet et validé la syntaxe du viewer. La qualification a atteint le contrôle de couverture mondiale avant d’expirer au plafond CI de 25 minutes. Le manifeste d’inspection complet n’a pas été écrit ; le viewer autonome final et le test mobile WebKit n’ont donc pas été produits ni exécutés.

L’artefact [16633044722](https://github.com/Keryas777/world-conquest/actions/runs/49011686344/artifacts/16633044722) fait 33 031 804 octets (SHA-256 du ZIP `6a2fea47613c66f600cad91870b8a56a0931f41d1b84165dabc6b656122e2ef2`). Il contient les deux graphes, les deux inventaires de villes, les géométries territoriales et topologiques, les empreintes des sources, le viewer et un checkpoint. Le checkpoint s’arrête à `world-cell-coverage-difference-started`. Les cellules sérialisées sont au nombre de 9 895, sans géométrie invalide ni cellule vide ; le calcul des adjacences a mesuré 26 177 relations exactes et 292 uniquement tolérées, sur 26 561 relations du graphe source. Ces compteurs restent intermédiaires et ne certifient pas la couverture collective. L’artefact ne contient ni manifeste final, ni diagnostics complets, ni HTML autonome.

Le blocage observé était le calcul direct des deux différences entre l’union mondiale des cellules et l’union mondiale des masques. Le correctif en préparation conserve l’union mondiale, les contrôles d’aire et la différence exacte de repli quand les masques se recouvrent. Lorsque les masques sont disjoints, il reconstruit les différences mondiales à partir des écarts déjà calculés pour chacun des 243 territoires, puis vérifie indépendamment l’identité d’aire à 0,001 km² près. Les unions de gains et de pertes, le calcul mondial et les exports reçoivent chacun leurs checkpoints avant/après ; les GeoJSON par territoire et mondial sont persistés avec SHA, variante et empreinte du graphe.

Les deux GeoJSON de couverture sont aussi repris dans les couches du viewer et contrôlés par le test mobile. Le HTML autonome évite d’embarquer ces deux fichiers une deuxième fois : leurs géométries sont déjà dans le GeoJSON de diagnostics que le viewer rend. Le manifeste d’entrée continue de vérifier leurs tailles et empreintes avant la création du HTML.

Le plafond CI reste 25 minutes et aucun seuil n’a été augmenté. La prochaine exécution doit démontrer si l’optimisation permet de terminer les diagnostics, le manifeste complet et Playwright WebKit mobile dans ces limites. Aucun résultat de couverture mondiale ni aucune qualification finale n’est encore acquis ; les décisions Abu Moussa/IR, RS–XK, NO–SJ, GB–SH et GB–IO restent expérimentales et soumises à validation humaine.

### Run `49017034339` — nouveau blocage identifié dans Method B

Le commit `adeec1491a29001db02f535649b8e24928ba1a88` a passé le build Release et la validation JavaScript. Le run [49017034339](https://github.com/Keryas777/world-conquest/actions/runs/49017034339) a expiré après 25 minutes dans `world-coverage-and-adjacency-validation`, avant le démarrage de l’export Phase 1.3. Les artefacts confirment qu’aucune cellule Phase 1.3 ni aucun inventaire nouveau n’a été produit dans cette exécution.

L’artefact [16636371681](https://github.com/Keryas777/world-conquest/actions/runs/49017034339/artifacts/16636371681) (5 650 058 octets, SHA-256 du ZIP `e25b96561f5f7891480eb854de514dc1bbb694fdacca338df77ee6dc73e94d4f`) contient trois fichiers seulement : le viewer, le graphe publié et `global-frontier-territory-source-provenance.json`. Le checkpoint Method B indique `world-coverage-and-adjacency-validation-started`, après 540 769 ms et avec 1 055 969 280 octets de mémoire vive. La validation des 243 surfaces territoriales avait duré 14 892 ms. Les logs donnent 381,2 s pour l’audit de topologie source, 4 041 faces polygonisées et la fin de l’union des surfaces territoriales ; aucun sous-checkpoint n’existait encore dans l’étape mondiale qui a consommé le reste du délai.

Le nouveau correctif en préparation ajoute des checkpoints séparés autour de l’union mondiale, de la différence de couverture, des adjacences, du littoral et des recouvrements. Lorsque les 243 géométries reconstruites sont chacune topologiquement égales au masque source et que leurs unions mondiales le sont aussi, Method B réutilise les adjacences, tolérances, recouvrements, littoral et différences d’aire déjà vérifiés sur les mêmes géométries. Pour les variantes qui ne satisfont pas ces égalités, il garde les contrôles recalculés. Si les territoires diffèrent mais que les masques sources sont disjoints, les écarts territoriaux déjà calculés servent à reconstruire la couverture mondiale, avec contrôle d’identité des surfaces ; le repli conserve l’overlay mondial direct en cas de masques source qui se recouvrent.

Cette exécution n’a donc pas encore testé l’optimisation Phase 1.3 des différences entre cellules et territoires ; elle s’est arrêtée en amont. Le prochain run doit d’abord valider la compilation et montrer si la réutilisation conditionnelle de Method B permet d’atteindre la régénération des cellules et l’export. Le viewer mobile et le manifeste complet ne sont toujours pas validés.

L’audit ciblé déclenché par le commit `765e6131fa24f8f293ed607d0008a4be5a03076b` a terminé avec succès au run [49020445110](https://github.com/Keryas777/world-conquest/actions/runs/49020445110). Il a pris **824,7 s** ; le build Release a réussi, mais la qualification Phase 1.3 et WebKit mobile ont été ignorés par le filtre de périmètre. L’artefact [16637286110](https://github.com/Keryas777/world-conquest/actions/runs/49020445110/artifacts/16637286110) fait 4 816 665 octets (SHA-256 `2f80d84e1d9b292e32ca8851a34f81fa58e34c048ddc552419098ac4932b3d21`) et contient le graphe, le viewer et le rapport d’adjacences. Il confirme 327 → 323 adjacences exactes, 4 retirées (`AL-RS`, `GB-IO`, `GB-SH`, `NO-SJ`), aucune ajoutée et zéro relation uniquement tolérée. Les cinq empreintes Natural Earth et le SHA du graphe correspondent à l’audit déjà décrit ci-dessus. La modification de `calculationVersion` vers `method-b-phase13-v2` force maintenant le prochain commit à déclencher la vraie qualification Phase 1.3.

### Résultat du run `49004988012` — sorties partielles, qualification non terminée

Le build Release et la validation JavaScript ont réussi. L’étape géographique a produit et persisté les deux inventaires, le graphe Voronoï expérimental complet et les couches territoriales/topologiques. Son budget interne commun de 19 minutes a toutefois expiré à l’étape `published-cell-off-mask-components`, après 4 000/9 895 cellules examinées. Le checkpoint reste donc `running`, le manifeste d’entrée `partial`, et aucune qualification complète n’est déclarée. Le code retournait jusque-là un statut de processus réussi malgré le rapport Method B `failed`; le lancement Phase 1.3 vérifie désormais la présence d’un manifeste complet et d’un rapport Method B terminé.

L’artefact intermédiaire est [le run 49004988012](https://github.com/Keryas777/world-conquest/actions/runs/49004988012), artefact `16630976350` (33 050 496 octets, SHA-256 `ea741bd2257cbaa635dab3ff8f1ae011019aec00c2b62477ab61636f9dcee43d`). Il contient 12 fichiers, dont les graphes publié et expérimental, les 2 inventaires, les GeoJSON des territoires et de la topologie, les sources hachées et le checkpoint. Il ne contient pas les diagnostics finaux, le manifeste d’inspection ni le HTML autonome. Il n’est donc pas encore un viewer utilisable. Le test WebKit a échoué ensuite parce que le workflow avait lancé le test classique sur cet artefact partiel, qui n’a pas `global-frontier-results.json`. Le workflow ne lance maintenant le test mobile que si le manifeste d’inspection Phase 1.3 existe.

Les mesures calculées avant l’arrêt et réellement persistées sont les suivantes :

- 9 895 cellules sérialisées, 243 codes territoriaux, zéro cellule vide et zéro géométrie invalide après sérialisation ; le graphe expérimental compte 26 469 arêtes contre 26 561 dans le graphe publié. Les compteurs du moteur sont 26 177 adjacences exactes et 292 admises uniquement par tolérance ; la comparaison des identifiants d’arêtes persistés donne 92 relations retirées et aucune ajoutée.
- Le GeoJSON topologique contient 322 adjacences exactes des masques sources et 322 après reconstruction B ; les deux ensembles sont identiques. Il distingue aussi 19 adjacences historiques publiées qui ne correspondent pas aux masques corrigés. Ces relations historiques ne doivent pas être confondues avec les 92 arêtes de cellules retirées.
- L’inventaire contient 373 villes hors masque avant et 373 après ; aucune ville ni aucun quota n’a été déplacé. Répartition après correction : 6 à 0–10 m, 43 à 10–100 m, 214 à 100 m–1 km, 102 à 1–10 km et 8 à plus de 10 km. Les causes probables sont 255 cas côtiers/îles ou faible résolution, 67 villes couvertes par un autre masque, 44 écarts de coordonnées/cartographie, 6 affectations importantes/îles omises et 1 décalage de frontière.
- Trois enregistrements changent uniquement de territoire alternatif le plus proche, pas de distance ni de rattachement de la ville : Kīsh passe d’AE à 189 km d’AE contre 124 km avant ; Georgetown (SH) de GB à LR ; « Downtown » (IO) de GB à MV. Ces déplacements apparents du candidat alternatif reflètent les masques exclusifs testés.
- Les distances restent des estimations : NTS choisit le point le plus proche en longitude/latitude, puis Haversine mesure jusqu’à ce point. 45 dossiers portent le drapeau haute latitude, 31 celui de sensibilité à l’antiméridien ; 7 portent les deux. Aucun déplacement automatique n’en découle.
- Les corrections exclusives éliminent les recouvrements mesurés RS/XK (10 895,06 km²), NO/SJ (455,24 km²), GB/SH (367,35 km²) et GB/IO (42,22 km²), sans ajouter de ville hors masque. Elles restent expérimentales.
- Natural Earth identifie l’entité d’Abū Mūsá comme la feature 85 de `ne_10m_admin_0_disputed_areas.geojson` : `breakName = Abu Musa I.`, `name/admin = Iran`, `ISO_A2_EH = IR`, emprise 55,012055–55,054373°E / 25,854641–25,892890°N, surface 11,7461 km². La cellule GeoNames 400747 reçoit expérimentalement `territoryCode IR`, tout en conservant `ownerCode AE`. La géométrie source est entièrement représentée dans l’intersection AE/IR et le recouvrement AE/IR tombe à zéro dans cette variante. Cette décision politique et géographique attend toujours la validation de Jérôme.

Les empreintes des cinq sources Natural Earth et du graphe sont inscrites dans l’artefact. Pour les deux ensembles de frontières territoriales, les 322 paires exactes calculées sont identiques ; les audits de couverture complète des cellules, trous, surfaces, composants, chevauchements et diagnostics de Douala doivent encore être terminés. Le plafond CI de 25 minutes n’a pas été modifié. Le compteur de 19 minutes est maintenant séparé entre la reconstruction/validation Method B et l’export Phase 1.3 ; les deux étapes gardent leur propre checkpoint et la vérification finale rejette tout résultat partiel.

### Audit ciblé des masques exclusifs — run `49008903009`

Le run [49008903009](https://github.com/Keryas777/world-conquest/actions/runs/49008903009), sur le commit `051694a865df47911ca5b7e068d3ed060abf95ba`, a réussi la compilation Release, le contrôle JavaScript et l’audit d’exclusivité ciblé. L’audit a pris **1 094,6 s** et le processus a atteint **523 472 896 octets** de mémoire. Le test WebKit a été ignoré à juste titre dans ce mode : aucun manifeste Phase 1.3 complet n’était produit. L’artefact [16631579758](https://github.com/Keryas777/world-conquest/actions/runs/49008903009/artifacts/16631579758) fait 4 815 810 octets (SHA-256 du ZIP `fc6fdff19570708a0169e08face0fbd2ccf93eae076ced83fe9dce5a5c6ac8c2`) et contient l’HTML général du labo, le graphe publié et le rapport d’audit ; il ne constitue pas encore le viewer autonome Phase 1.3.

La comparaison porte sur les mêmes 243 masques et les 9 895 mêmes cellules : version canonique « sans repli POSTAL + Crimée exclusive de RU » contre la variante expérimentale avec RS/XK, NO/SJ, GB/SH et GB/IO rendus exclusifs. Les résultats persistés sont :

- 327 adjacences exactes avant, 323 après ; **4 retirées et aucune ajoutée**. Il n’y a aucune relation uniquement admise par tolérance dans ces deux jeux d’adjacences.
- Les quatre paires exactes retirées sont `AL-RS`, `GB-IO`, `GB-SH` et `NO-SJ`. `RS-XK` et `AL-XK` restent exactes. La perte de `AL-RS` s’ajoute aux trois relations directement touchées par les corrections insulaires et justifie le contrôle visuel de la frontière Serbie–Kosovo–Albanie.
- Les 243 territoires sont présents, non vides et valides dans les deux variantes. Le nombre de composants (3 842) et d’anneaux intérieurs (7) reste identique. L’union mondiale reste à environ **134 446 288,681 km²** ; son écart numérique est inférieur à 0,000001 km².
- Les recouvrements positifs passent de 5 paires à 1. Les quatre recouvrements supprimés mesurent RS/XK **10 895,055 km²**, NO/SJ **455,240 km²**, GB/SH **367,349 km²** et GB/IO **42,219 km²**. Le seul recouvrement restant est AE/IR, **11,746 km²**, correspondant à Abū Mūsá et traité séparément par la variante Phase 1.3 expérimentale.
- L’inventaire des villes hors masque reste à 373 avant et après ; aucun identifiant GeoNames n’est ajouté ou résolu, et aucun quota n’est modifié.

Le graphe inclus dans l’artefact a été haché indépendamment : SHA-256 `1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7`, identique à l’empreinte historique. Le rapport du run cible référence le run parent `48908897465` / artefact `16587773230`, qui porte les empreintes des cinq fichiers Natural Earth. Le format du rapport cible ne recopiait pas ces empreintes ; le code de reprise les ajoute maintenant, avec le SHA-256 du graphe, pour éviter de dépendre de cette référence indirecte.

Ces quatre retraits de masque expliquent **4 des 19 relations publiées précédemment signalées comme incompatibles avec les masques corrigés** (`AL-RS`, `GB-IO`, `GB-SH`, `NO-SJ`). Les 15 autres écarts restent des divergences entre le graphe cellulaire publié et les masques exacts ; ils ne sont pas causés par ces quatre corrections. Les 92 arêtes de cellules retirées dans l’artefact partiel antérieur sont un autre diagnostic et ne doivent pas être comparées directement à ces paires de territoires.

### Optimisations et contrôle mobile préparés pour la prochaine CI

Method B passait ses géométries de surfaces gagnées/perdues au viewer sous forme de métriques seulement ; l’exporteur lançait une seconde paire d’opérations `Difference` pour les dessiner. Le contexte Phase 1.3 transmet maintenant les géométries calculées par Method B et réutilise exactement celles-ci ; les petites différences sous le seuil d’affichage ne sont pas conservées en mémoire. Le calcul des aires par territoire réutilise également les aires déjà mesurées. Le checkpoint consigne explicitement la portée du budget (export autonome ou étape Phase 1.3) et son temps écoulé.

Le workflow vérifie maintenant le manifeste mobile dans les deux emplacements possibles : le résultat produit par une qualification complète ou l’artefact téléchargé lors d’une modification viewer seule. Il ne relance pas le diagnostic ciblé de Douala après une qualification Phase 1.3 complète. Ces changements restent à compiler et à valider par la prochaine exécution CI ; le SDK .NET n’est pas installé dans l’environnement local. Le plafond de 25 minutes n’a pas été augmenté.


### Run `49022109540` — calculs sauvegardés, export interrompu

Le run [49022109540](https://github.com/Keryas777/world-conquest/actions/runs/49022109540), sur `2670fed45d1b3ad5a24be1eda4e2619a7365a3c2`, a réussi la compilation Release et la validation JavaScript, puis a expiré au plafond de 25 minutes pendant l’export Phase 1.3. Le job est `150785960271`. Aucun test WebKit ni manifeste d’inspection final n’a été produit ; cet artefact reste partiel.

L’artefact [16637529605](https://github.com/Keryas777/world-conquest/actions/runs/49022109540/artifacts/16637529605) fait 10 185 040 octets (SHA-256 du ZIP `8cb6b64a588c3cc1e2e3c9f6efa86568e7fb7469380f03b14f7cc067f547dab6`). Il contient les deux inventaires complets, le graphe expérimental, le graphe publié, la provenance, le viewer et le checkpoint. Le graphe expérimental a 9 895 IDs uniques sur 243 territoires. Le checkpoint persistant indique `cell-coverage-geojson-export-started`, 243 territoires et 486 différences cellule/territoire, après 138 584 ms de l’étape d’export et avec 1 834 373 120 octets de mémoire vive. Les géométries de différence n’ont pas encore été persistées dans cet artefact.

Les deux inventaires contiennent les mêmes 373 villes et les mêmes distances par tranche : 6 à 0–10 m, 43 à 10–100 m, 214 à 100 m–1 km, 102 à 1–10 km et 8 à plus de 10 km. Après correction, les causes attribuées sont 255 candidats côtiers/îles/faible résolution, 67 villes couvertes par un autre masque, 44 candidates de précision cartographique ou coordonnées, 6 cas importants d’affectation/île omise et 1 candidat de décalage de frontière. Avant correction, les deux derniers groupes « côte » et « frontière » comptaient respectivement 253 et 3 ; les autres groupes sont inchangés. Aucun déplacement de ville ni changement de quota n’est appliqué.

La comparaison avant/après ne montre que trois lignes modifiées et aucune ne change la distance de la ville à son masque attendu : Kīsh (GeoNames 126914) voit sa distance vers le territoire alternatif le plus proche passer de 124 326 à 189 445 m ; Georgetown aux îles Sandwich du Sud (2 411 397) passe de GB à LR comme alternative, désormais à 1 549 km ; « Downtown » dans le territoire britannique de l’océan Indien (7 503 195) passe de GB à MV, désormais à 736 km. Ces valeurs sont des candidats de diagnostic calculés sur les masques exclusifs expérimentaux. La méthode de distance reste signalée approximative pour 45 dossiers de haute latitude et 31 sensibles à l’antiméridien (7 portent les deux drapeaux).

La source du blocage est l’export de 486 géométries avant les diagnostics ; les mêmes géométries étaient ensuite converties une seconde fois dans le GeoJSON général. Le plafond de 19 minutes reste celui de l’export Phase 1.3 ; il n’a pas été relevé. Le plafond de 25 minutes porte sur l’étape entière, qui comprend également la reconstruction Method B.

### Reprise incrémentale de l’export — en attente de CI

Le correctif prépare un seul export des différences cellule/territoire et mondiales dans leurs fichiers GeoJSON dédiés. Le viewer chargera ces couches depuis les résultats C# et les réunira en mémoire avec les diagnostics pour l’affichage ; le GeoJSON général n’effectuera plus leur seconde conversion. Le package HTML autonome embarquera les deux fichiers dédiés et les tests vérifieront la cohérence des métriques et l’absence de doublons.

Pour permettre une reprise réelle après un nouveau timeout, chaque géométrie cellule/territoire sera sauvegardée en NDJSON avec une empreinte propre, puis synchronisée sur disque tous les 25 objets. Le sidecar attache le progrès à la version de calcul, au SHA du graphe, à la variante et aux empreintes Natural Earth. Le prochain run ne réutilisera que les enregistrements compatibles, validera leurs empreintes, supprimera une éventuelle dernière ligne interrompue, puis terminera le GeoJSON par copie en flux. Le workflow recherchera le dernier artefact partiel de cette branche et restaurera ces deux checkpoints avant la qualification ; aucune donnée de production n’est impliquée.

Cette implémentation est versionnée `method-b-phase13-v3`. La compilation et le viewer seront revérifiés dans la prochaine CI ; le succès complet de la qualification, du packaging autonome et des tests WebKit mobile reste à démontrer. Les résultats d’adjacence cellulaire, de couverture collective, de trous, de chevauchements, de côtes, de composants et la décision Abū Mūsá restent non certifiés par ce run.


## Phase 1.3 — reprise du checkpoint et réduction du dissolve global (12 décembre 2026)

Le run [49027209848](https://github.com/Keryas777/world-conquest/actions/runs/49027209848), job `150802453998`, a compilé la branche `61d371a8100947dd1a75b4967632e36bea811b59` et exécuté les validations JavaScript et .NET Release. L’étape géographique a atteint le calcul des unions des différences de couverture et a expiré au plafond CI de 25 minutes, avant les diagnostics finaux et les tests WebKit.

L’artefact intermédiaire [16639454493](https://github.com/Keryas777/world-conquest/actions/runs/49027209848/artifacts/16639454493) pèse 71 907 358 octets (SHA-256 `88a48dd9f926cc4525b0eba14f07853cecf9868e40c86459bdd2175b74ea7234`). Il contient les inventaires avant/après, le graphe expérimental de 9 895 cellules, les sorties territoriales et topologiques, et 486/486 géométries d’écart territorial dans le checkpoint de progression. Les 486 lignes NDJSON ont toutes leur empreinte SHA-256 valide. La variante, les empreintes des sources, la compatibilité `method-b-phase13-v3` et le SHA du graphe sont inscrits dans les métadonnées.

Le dernier checkpoint est `world-cell-coverage-gain-union-started`, après la sérialisation des données utiles et l’union du monde cellulaire. Le coût venait du dissolve global répété des différences territoriales déjà calculées. Le code reprend maintenant leurs mesures et leurs géométries lorsque les masques ont zéro chevauchement de surface, tout en conservant l’identité indépendante entre les surfaces des unions mondiales des masques/cellules et les surfaces gagnées/perdues sommées par territoire. Si des chevauchements de surface existent, le repli garde la différence mondiale indépendante. Le GeoJSON mondial référence les 486 géométries du fichier territorial ; le viewer réutilise ces mêmes objets pour son calque mondial, sans nouvelle géométrie ni copie dans le fichier général des diagnostics.

Ce changement ne modifie ni les données publiées ni les règles géographiques. La qualification complète, les résultats mobiles et le viewer final restent à confirmer par le prochain run.


### Run 49031151181 — partition shortcut rejected by independent area identity

Le run [49031151181](https://github.com/Keryas777/world-conquest/actions/runs/49031151181), sur le commit `2d4094a08b5178aebb73a66b4aec7370adfd7899`, a réussi la validation JavaScript et la compilation .NET Release. Il a régénéré les 9 895 cellules et persisté leur graphe avant d’atteindre la couverture mondiale. Résultats sérialisés : 0 cellule invalide, 0 cellule vide, 26 177 adjacences exactes et 292 admises uniquement par tolérance, sur 26 561 arêtes historiques.

L’artefact partiel [16640989731](https://github.com/Keryas777/world-conquest/actions/runs/49031151181/artifacts/16640989731) pèse 71 926 588 octets (SHA-256 du ZIP `7c64ba9ea8a66cb9cfb81f9f4381e3af16e25b5bc6d14a4d04bad65c4182e0e7`). Il contient les deux inventaires, le graphe expérimental, les 486 géométries d’écart territorial, les territoires reconstruits, l’audit topologique, la provenance, leurs empreintes et un checkpoint au début du calcul des différences mondiales.

L’audit a arrêté la qualification, comme prévu, car le raccourci partitionné ne reproduit pas l’union indépendante : résidu d’identité de surface `2.238681331753213 km²`. Les écarts territoriaux sérialisés donnent 130.11585790155283 km² gagnés et 129.38034780512257 km² perdus, tandis que le contrôle mondial indépendant ne confirme pas leur identité. Le test a donc révélé une vraie divergence ; le seuil n’est pas relevé et le contrôle n’est pas supprimé. La voie de calcul rapide n’avait pas intégré les chevauchements de cellules interterritoriaux ni les exceptions de l’audit de chevauchement à ses conditions d’éligibilité.

Le correctif de ce commit n’utilise les différences territoriales comme partition mondiale que si les masques sont exclusifs, si l’audit ne trouve aucun chevauchement positif entre cellules de territoires différents et si aucune intersection n’a échoué. Sinon, il conserve le calcul mondial indépendant, inscrit au checkpoint les compteurs d’overlap/erreurs et exige l’identité de surface dans les deux voies. Le test mobile vérifiera également cette identité lorsque le viewer charge les géométries mondiales indépendantes. Aucun manifeste final ni test WebKit n’a été produit par ce run.


### Run 49034872112 — overlap diagnostic and serialized-geometry precision

Le run [49034872112](https://github.com/Keryas777/world-conquest/actions/runs/49034872112), sur `d09fa34f9fcbb9f00fab8fd58dd8306abb86c195`, a réussi la validation JavaScript et la compilation .NET Release. Il a régénéré les 9 895 cellules : 0 invalide, 0 vide, 26 177 adjacences exactes et 292 admises uniquement par tolérance, sur 26 561 relations publiées. L’audit topologique des territoires a également conservé les 322 paires exactes des masques par Method B, sans paire par tolérance.

Le run [49034872112](https://github.com/Keryas777/world-conquest/actions/runs/49034872112) a atteint le calcul mondial indépendant, puis l’étape a expiré après son plafond inchangé de 25 minutes. L’artefact partiel [16643925299](https://github.com/Keryas777/world-conquest/actions/runs/49034872112/artifacts/16643925299) pèse 71 907 784 octets (digest ZIP SHA-256 `8d5b1f1761f533f127c87077cb53dd11a764feae33324025f8919ba7fb5c2a00`). Son checkpoint indique 0 recouvrement positif entre masques, 2 366 paires de cellules interterritoriales en recouvrement positif, pour 1.8286052134974398 km² cumulés, et 0 exception d’intersection. Le repli vers l’overlay mondial était donc justifié, mais il n’a pas fini dans le budget disponible. Aucun manifeste final et aucun test WebKit n’ont été produits.

L’inspection du chemin de sérialisation montre un arrondi commun des coordonnées à 5 décimales avant le rechargement et l’audit des cellules. Comme les cellules sont ensuite testées après sérialisation et que les masques sont exclusifs, cet arrondi est la cause probable des franges qui se recouvrent ; cette hypothèse doit encore être confirmée par le prochain run.

Le correctif de ce commit porte la précision GeoJSON de la seule Phase 1.3 à 9 décimales. Les autres appels au sérialiseur conservent leur précision existante. La version de calcul passe à `method-b-phase13-v4`, ce qui invalide les géométries d’écart v3 devenues incompatibles. Le contrôle des chevauchements, le repli mondial indépendant et le résidu d’identité de surface restent actifs ; aucune différence globale n’est acceptée sans validation par ce contrôle.


### Artefact 16624736184 — contrôle des données réellement sauvegardées

L’artefact intermédiaire du run [48990384256](https://github.com/Keryas777/world-conquest/actions/runs/48990384256/artifacts/16624736184) a été récupéré et vérifié. Le ZIP pèse 20 503 312 octets (SHA-256 `6034e0919aa55a5cce0cdfa9a7bec5996519eb8e42fbadc60c3715500ba01154`) et ne contient que cinq fichiers : le graphe publié, la provenance, la carte des territoires et l’index du viewer, plus le checkpoint.

Le checkpoint sauvegardé s’arrête à `regenerated-cell-adjacency-in-progress`, avec 9 000/9 895 cellules, 25 067 adjacences exactes, 290 par tolérance et zéro exception. Les logs plus tardifs du même run indiquaient 26 177 exactes et 292 par tolérance, mais ces valeurs finales et les données associées n’étaient pas persistées dans cet artefact. Aucun inventaire final, graphe régénéré, résultat de couverture cellulaire ou manifeste complet n’y figurait. Le SHA du graphe source est `1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7`. La provenance confirme `experimentalOnly=true` et `publishedGraphModified=false`.

### Run 49038355694 — précision v4 et repli mondial trop coûteux

Le run [49038355694](https://github.com/Keryas777/world-conquest/actions/runs/49038355694) a réussi la validation JavaScript et la compilation .NET Release, puis a expiré au plafond inchangé de 25 minutes pendant le calcul des différences mondiales. La reconstruction a conservé 9 895 cellules uniques sur 243 territoires, 0 cellule invalide ou vide, 26 177 adjacences exactes et 292 admises uniquement par tolérance, sur 26 561 arêtes historiques.

L’artefact partiel [16645240687](https://github.com/Keryas777/world-conquest/actions/runs/49038355694/artifacts/16645240687) pèse 35 890 701 octets (SHA-256 du ZIP `7a954932a07f75529d8758b5b78f9d464c1f83914dc67dd6a3fbc5c7865bf7aa`). Il contient 15 fichiers et 116 729 179 octets décompressés, dont les deux inventaires de 373 villes, le graphe expérimental, les géométries territoriales et topologiques, 377/377 géométries de couverture cellule/territoire, leurs empreintes, le sidecar de compatibilité et le checkpoint. Le SHA source est `1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7`; la version de calcul est `method-b-phase13-v4`, la précision GeoJSON 9 décimales, et les empreintes des cinq sources Natural Earth sont incluses.

Le passage de 5 à 9 décimales a fait passer les recouvrements positifs interterritoriaux de 2 366 paires et 1,828605213 km² à 2 360 paires et 0,000156259 km² cumulés (environ 156 m²). Les masques source restent sans recouvrement positif et l’audit d’intersections ne relève aucune exception. Le garde-fou a donc correctement refusé la voie partitionnée et choisi le repli indépendant ; ce dernier est resté bloqué au début de la différence mondiale. L’artefact ne contient donc ni manifeste final, ni diagnostics finaux, ni GeoJSON mondial achevé, et le test WebKit mobile a été sauté.

### Correction ciblée du repli mondial

La voie rapide continue de réutiliser les surfaces territoriales mesurées uniquement lorsque les masques sont exclusifs, qu’aucun recouvrement cellulaire positif n’est trouvé et que l’audit d’intersections est complet. Pour les autres cas, le moteur construit maintenant les unions des différences territoriales déjà calculées, puis retire l’union complète des masques source ou des cellules régénérées selon le côté de la différence. Les deux ensembles sont ainsi dédupliqués avant la mesure mondiale, sans dissoudre de nouveau toutes les géométries cellulaires contre les masques.

L’identité indépendante entre les aires des unions mondiales source/régénérée et les surfaces mondiales gagnées/perdues reste obligatoire avec le seuil existant de 0,001 km². Des checkpoints entourent les deux unions et les corrections mondiales. Les géométries territoriales déjà sauvegardées restent compatibles avec v4 ; la reprise invalidera uniquement une éventuelle sortie mondiale absente ou incomplète. Aucun déplacement de ville, changement de quota, modification des données publiées ou déploiement n’est effectué.

### Reprise du repli mondial — overlays robustes et checkpoints rechargeables (13 décembre 2026)

Le checkpoint du run `49041335815` s’arrêtait à `world-cell-coverage-global-residual-correction-started`. L’artefact [16645618928](https://github.com/Keryas777/world-conquest/actions/runs/49041335815/artifacts/16645618928) contient effectivement les deux inventaires de 373 villes, les 9 895 cellules, les couches territoriales et topologiques ainsi que les 377/377 géométries d’écart par territoire réutilisables. Il ne contient pas les résidus mondiaux terminés, les diagnostics finaux, le manifeste d’inspection ni l’HTML autonome. Les logs montrent un `TopologyException` de segment presque croisé pendant le premier overlay de résidu ; l’exception n’est pas un timeout du budget de 19 minutes.

La reprise ajoute un repli ordonné pour les différences géométriques : différence standard, `OverlayNGRobust`, puis réparations par `GeometryFixer` et précision réduite aux échelles déjà utilisées par Method B (`1e12`, `1e10`, `1e9`). Une géométrie invalide n’est plus transformée silencieusement en `Buffer(0)` ; chaque recours robuste et chaque essai de précision réduite sont comptés, et l’identité indépendante des surfaces mondiales garde son seuil de 0,001 km².

Chaque résidu mondial gagné/perdu a maintenant son checkpoint de début et de fin. Son résultat WKB est écrit immédiatement, accompagné d’un sidecar qui consigne le SHA de la branche productrice, la variante, le SHA du graphe, les empreintes des sources, les empreintes des deux entrées et la géométrie résultante. Une reprise ne recharge un résultat que si toutes les empreintes d’entrée et de sortie, la variante, les versions de calcul et du cache concordent. Le workflow restaure aussi ces caches depuis le dernier artefact partiel ; ainsi, si le second overlay ou l’export ultérieur échoue, le premier overlay validé ne sera pas recalculé.

La réutilisation des différences territoriales v4 et le mode `viewer_only` sur artefact complet restent actifs. Les plafonds restent inchangés : 19 minutes de budget interne et 25 minutes pour l’étape CI. Aucun calcul de qualification, build .NET ni test WebKit n’est disponible localement, car le SDK .NET n’est pas installé ; cette correction doit encore passer la prochaine CI complète. Les résultats persistés de cette reprise restent expérimentaux et aucune publication ou donnée de production n’est modifiée.

La première CI du commit `5617b630540609546b5d188f64ed5980bc9ca325` (`49044946825`, job `150859953868`) s’est arrêtée pendant le build : NTS 2.6.0 n’accepte pas un `GeometryFactory` dans le constructeur de `WKBReader`. La qualification n’a donc pas commencé et aucun résultat géographique nouveau n’est revendiqué. La restauration du checkpoint v4 depuis l’artefact partiel précédent a, elle, réussi. Le lecteur est maintenant créé avec le constructeur par défaut de NTS 2.6.0 ; cette correction de compilation seule attend sa vérification par une nouvelle CI séquentielle. L’artefact de ce run interrompu est `16646019098` (5 080 702 octets, SHA-256 du ZIP `773ed3111dd22d2077f070cecb73279b408878391163c3feba81badfc8f3e8ea`).

### Run 49045211149 — résultats persistés et écart de mesure

Le run `49045211149` sur `768377ef8ff0ecc6865073160dbb296939d62d88` a compilé en Release, restauré avec succès le checkpoint de couverture v4 (377/377 géométries), puis terminé la régénération et la validation des cellules. Il a persisté 9 895 cellules uniques, 0 géométrie invalide ou vide, 26 177 adjacences exactes et 292 admises seulement par tolérance, sur 26 561 arêtes historiques. Les couches territoriales, l’inventaire avant/après et la topologie ont aussi été sauvegardés.

La qualification a ensuite échoué au contrôle d’identité des aires, avec un écart annoncé de `0,3472834825515747 km²`. Les deux corrections géométriques mondiales sauvegardées ont des WKB valides de 9 octets et une aire nulle. L’inspection du calcul a montré que `RingAreaKm2` transformait les sommets en projection cylindrique équivalente, puis reliait ces sommets transformés par des cordes. Cette approximation varie quand un overlay insère un sommet au milieu d’un segment ; elle ne convient donc pas à une identité additive des unions.

La correction en cours calcule l’intégrale de surface le long des segments linéaires longitude/latitude après projection équivalente, ce qui reste invariant quand un sommet colinéaire est inséré. Elle comprend des auto-contrôles sur un rectangle analytique, un segment scindé et des distances près de l’antiméridien et à haute latitude. Les aires déjà publiées dans l’artefact de ce run restent provisoires et ne doivent pas être utilisées comme résultat final.

Le ZIP partiel [16647578361](https://github.com/Keryas777/world-conquest/actions/runs/49045211149/artifacts/16647578361) pèse 35 893 676 octets (SHA-256 `1c1abe7c36bb02c3b67d5fc1258a817333cead953eaffa73433a18b267ed9d2f`). Il contient 19 fichiers, dont le checkpoint, les deux résidus mondiaux et leurs sidecars, les 377/377 géométries de couverture, le graphe expérimental, les deux inventaires, les couches territoriales et le viewer. Le test Playwright WebKit n’a pas été exécuté, car la qualification n’a pas produit de manifeste complet. Aucune donnée publiée n’a été remplacée et les étapes de publication sont restées ignorées par le run PR.

### Distances des villes — remplacement de l’approximation planimétrique

Le contrôle indépendant des 373 villes a révélé cinq changements de tranche entre l’ancienne distance de Haversine vers le point le plus proche calculé en longitude/latitude plane et le minimum sur les arcs sphériques des sommets de frontière : Luleå (`1–10 km` → `100 m–1 km`), Vopnafjörður (`10–100 m` → `0–10 m`), Puerto Deseado (`100 m–1 km` → `10–100 m`), Coral Harbour et Sept-Îles (`1–10 km` → `100 m–1 km`). Le nouveau modèle traite directement les arcs sur la sphère, y compris l’antiméridien, et consigne le rayon terrestre, la méthode, le SHA et les empreintes des sources. Les comptes provisoires 6/43/214/102/8 de l’ancien calcul sont donc retirés en attente du recalcul C#.

Les géométries et les coordonnées des villes restent intactes ; aucune ville n’est déplacée et aucun quota n’est modifié. L’affectation expérimentale d’Abou Moussa reste soumise à validation humaine. Les limites explicites du calcul métrique sont la Terre sphérique et la résolution des sommets Natural Earth, et non l’ellipsoïde WGS84.

Le run `49048449652` du commit `21db5039e456ccf7a23d6694e2748a57b68f9519` a validé la restauration du checkpoint et le JavaScript, puis s’est arrêté au build Release avant la qualification. Le nouveau calcul avait supprimé une fonction Haversine encore appelée par le rapport des écarts d’adjacence. Elle est remplacée par une distance point-à-point sphérique réutilisant le même rayon terrestre ; aucun résultat géographique de ce run n’est revendiqué. La correction doit être validée dans le prochain run séquentiel.

### Run 49048680139 — qualification achevée, anomalie du test mobile

Le commit `d13c3a7bcf67db9adfef5c4bf284e6d26b0f853e` a passé la validation JavaScript, la compilation Release et l’étape complète de qualification Phase 1.3. Le calcul C# a terminé en 250,2 s et a écrit un checkpoint `complete`. Le job `150872209645` a ensuite échoué dans Playwright WebKit mobile, au sélecteur de catégorie : le test demandait `world-cell-coverage`, catégorie absente lorsque les résidus mondiaux gagnés/perdus sont nuls. Les 377 géométries gagnées/perdues par territoire sont, elles, présentes dans leur fichier dédié. Le test est corrigé pour sélectionner les catégories réelles `cell-coverage-gained` et `cell-coverage-lost` et vérifier leurs anomalies. Aucun geste ultérieur du test n’a été exécuté dans ce run ; le correctif attend un nouveau run viewer-only fondé sur l’artefact complet existant.

L’artefact [16648827910](https://github.com/Keryas777/world-conquest/actions/runs/49048680139/artifacts/16648827910) pèse 71 432 539 octets (SHA-256 ZIP `6a4f9e0c69548aef92525e0964e324f05fbe782d900918916d17d494457b89a3`). Ses 23 fichiers comprennent les deux inventaires CSV/JSON, les graphes, les territoires, les couches topologiques et diagnostiques, les couvertures territoriale et mondiale, les manifestes et le viewer autonome `phase13-standalone.html` (110 523 135 octets ; SHA-256 `d98c2c60c21461f5ed391298acaf8ede3d064e8b7827f2a8c3bea1d8cca9b144`). Les données indiquent le SHA de branche `d13c3a7…`, le graphe source `1a472b806de5fcc68df5271da2e1f4c477fc2657bee7eae94574fe14f19278c7`, la variante expérimentale, les cinq empreintes Natural Earth, `method-b-phase13-v4`, le modèle surfacique `analytic-equal-area-cylindrical-lonlat-v1` et le modèle métrique sphérique `spherical-mask-boundary-v1`.

#### Qualification des masques et des cellules

Method B a reconstruit 243 territoires sur 243, topologiquement égaux à leurs masques, sans surface gagnée ou perdue, géométrie invalide, recouvrement positif entre masques, adjacence perdue/ajoutée entre masques ni différence de côte. Les 322 adjacences territoriales exactes sont retrouvées exactement par Method B ; aucune n’est uniquement admise par tolérance.

La régénération conserve les 9 895 identifiants de villes et 243 territoires. Après sérialisation : zéro cellule invalide et zéro cellule vide ; aucune composante ou aucun anneau n’est perdu ou ajouté par sérialisation. Douala (`2232593`) reste présente dans CM, valide, couverte par son masque et possède les mêmes quatre voisins qu’au graphe source. Le graphe source comptait 26 561 relations entre cellules ; 26 177 sont exactes après régénération, 292 sont uniquement admises par tolérance, 92 ne sont pas retrouvées et aucune nouvelle relation n’est ajoutée. Les identifiants des 92 relations perdues figurent dans `global-frontier-experimental-voronoi-graph.json`. Les intersections d’adjacence et de chevauchement n’ont levé aucune exception.

La différence surfacique cumulée par territoire est de 0,000341608 km² gagnés et 0,000339311 km² perdus. La différence des unions mondiales est nulle pour les deux côtés ; les aires des unions sont 134 446 306,46984574 km² pour les masques et 134 446 306,469692 km² pour les cellules, soit un résidu d’identité de 0,000153750 km², inférieur au seuil maintenu de 0,001 km². Le repli mondial indépendant a été utilisé parce que l’audit détecte 2 360 paires de cellules de territoires différents avec des intersections positives totalisant seulement 0,000156193 km² ; aucune paire de même territoire ne se recouvre. Les deux géométries de résidu mondial sont vides et font neuf octets chacune.

Les unions territoriales parcellaires conservent toutes les composantes et tous les anneaux : 243 territoires sur 243 ont les mêmes nombres dans le masque et l’union de leurs cellules. À l’échelle des cellules individuelles, 14 géométries changent de nombre de composantes : le total passe de 15 214 à 15 194 (+1 sur Abū Mūsá, et des diminutions sur 13 villes), alors que le nombre total d’anneaux reste 14. Il s’agit d’une mesure avant/après la découpe des cellules par les masques, distincte du contrôle de sérialisation. L’audit ne conclut pas que ces pièces sont des îles légitimes perdues : les métriques d’union confirment la conservation des composantes territoriales. Les villes et composants concernés restent inspectables dans le viewer et le graphe.

Le diagnostic des anneaux mondiaux recense 7 anneaux dans l’union des masques contre 1 577 dans l’union des cellules régénérées, avec des aires cumulées proches : 402 023,913042 km² contre 402 023,913197 km². Cet écart de comptage reste visible et doit être interprété visuellement ; il ne s’accompagne pas d’un résidu d’aire mondial au-delà du seuil.

#### Villes hors masque et distances

Les inventaires avant/après contiennent chacun les 373 villes, sans déplacement ni changement de quota. Avec la distance minimale sur arcs de grands cercles et un rayon terrestre de 6 371 008,8 m, les deux répartitions sont identiques : 7 villes à 0–10 m, 43 à 10–100 m, 216 à 100 m–1 km, 99 à 1–10 km et 8 à plus de 10 km. Comparées à l’ancien calcul planimétrique, cinq villes changent de tranche : Luleå (`604490`, 1 107,6 → 964,3 m), Vopnafjörður (`2625189`, 11,0 → 8,0 m), Puerto Deseado (`3840104`, 100,6 → 99,8 m), Coral Harbour (`5927708`, 1 064,6 → 795,9 m) et Sept-Îles (`6144312`, 1 029,8 → 989,3 m). Le modèle sphérique traverse correctement l’antiméridien, mais n’est pas un calcul ellipsoïdal WGS84 et dépend de la résolution des sommets de Natural Earth. 45 dossiers sont marqués haute latitude, 31 sensibles à l’antiméridien, dont 7 portant les deux marques.

Les causes proposées dans l’inventaire corrigé sont : 254 candidats côte/île/résolution, 67 villes couvertes par un autre masque (mapping/affectation à vérifier), 45 candidats de précision des coordonnées ou cartographique, 6 cas importants d’affectation ou d’île absente, et 1 candidat de décalage frontalier. Avant correction, les groupes côte/frontière comptaient 252/3 ; après, 254/1. Les autres groupes ne changent pas. Kafia Kingi (`373130`, SS) est à 27,6 km du masque attendu mais couvert par SD ; Dzhankoy (`709334`, UA) est à 27,5 km mais couvert par XC. Les six autres villes à plus de 10 km et toutes les alternatives proposées sont dans les inventaires complets, avec une distance métrique et une correction proposée par ville. Ces propositions restent des diagnostics, pas des déplacements automatiques.

#### Identités et adjacences territoriales

La géométrie Natural Earth d’Abū Mūsá provient de `ne_10m_admin_0_disputed_areas.geojson`, index 85, nom et administrateur `Iran`, `breakName = Abu Musa I.`, codes souverain/administratif `IRN`, et surface 11,746083 km². La variante la retire entièrement de AE, l’ajoute à IR et conserve le point-ville et son identifiant `400747` ; le propriétaire politique reste AE dans la proposition. Ce test est expérimental et requiert la validation de Jérôme avant toute adoption. Les documents déposés au Conseil de sécurité de l’ONU en 2026 confirment que les revendications de souveraineté iranienne et émiratie restent opposées ([Émirats, S/2026/520](https://digitallibrary.un.org/record/4119922) ; [Iran, S/2026/581](https://digitallibrary.un.org/record/4121469)) ; `territoryCode = IR` exprime ici le choix géographique fondé sur l’administration de fait, pas une décision sur la souveraineté.

Sur les 341 adjacences du graphe publié, 322 sont exactes dans les masques corrigés, 14 n’ont aucun contact des masques de référence et 5 sont supprimées par les corrections expérimentales : AE–IR, AL–RS, NO–SJ, GB–SH et GB–IO. Aucune de ces cinq n’est récupérée par tolérance ; aucune nouvelle adjacence territoriale n’apparaît. RS–XK est conservée comme adjacence exacte. Les exclusivités testées enlèvent les recouvrements Natural Earth de RS/XK (10 895,055 km²), NO/SJ (455,240 km²), GB/SH (367,349 km²) et GB/IO (42,219 km²). Ces changements demeurent expérimentaux.

Le test WebKit initial a uniquement atteint la sélection erronée de catégorie après avoir vérifié le chargement autonome, le SHA, les couches, les métadonnées et l’absence de requêtes de fichiers frères. Au run viewer-only `49051620052`, la sélection des catégories territoriales a réussi ; la recherche `AE` a ensuite sélectionné une ville dont le nom contenait ces lettres au lieu du masque AE. L’artefact complet réutilisé de ce run est [16648969650](https://github.com/Keryas777/world-conquest/actions/runs/49051620052/artifacts/16648969650), 71 432 539 octets (SHA-256 ZIP `1968165d0497153b2b4f8eb30d367a854425426a3f05996e689e3e3e5546d1df`). Le viewer donne maintenant priorité à une correspondance exacte de `territoryCode`, puis recherche une ville par ID ou nom.

Au run viewer-only suivant, `49052028683`, la recherche exacte `AE` et le chargement de la géométrie des 9 895 cellules ont été validés. Le test a ensuite échoué parce qu’il attendait le nombre de cellules dans le panneau de résultat, qui affichait normalement le masque sélectionné. L’artefact complet [16649509869](https://github.com/Keryas777/world-conquest/actions/runs/49052028683/artifacts/16649509869) pèse 71 432 550 octets (SHA-256 ZIP `e165be516629fe3990abac05093b64847ef41a534d72fede0d12f79adbcbea65`). Le test contrôle maintenant le compteur `canvas.dataset.phaseCellCount` déjà attendu et l’état coché de la couche, sans imposer au panneau de résultat un texte qui n’est pas son rôle. Ce dernier correctif attend une nouvelle CI viewer-only ; il ne relance ni le calcul C# ni la régénération des données.

Le viewer autonome n’a pas été publié : les étapes de publication du workflow PR sont restées ignorées. L’accès par URL Safari nécessite encore une prévisualisation isolée avec contrôle d’accès, qui sera proposée après le test mobile complet.


### Run 49052343322 — viewer-only WebKit mobile réussi

Le workflow viewer-only [49052343322](https://github.com/Keryas777/world-conquest/actions/runs/49052343322), lancé sur le commit `fec1e1da1c517ce4d90c262b0aab7035961ba58b`, a réutilisé les données géographiques complètes déjà qualifiées. La validation JavaScript, la compilation Release, la préparation du viewer et le test Playwright WebKit mobile ont réussi ; le calcul géographique complet et la régénération des 9 895 cellules ont été ignorés. Le job est `150884115114`.

Le test mobile confirme les modes de comparaison, les couches indépendantes, les métadonnées, la recherche GeoNames et territoriale, Douala, Abou Moussa, les filtres d’anomalies, la revue des adjacences, les cellules régénérées, le zoom, le déplacement et le pincement ; aucune erreur de page n’a été relevée.

L’artefact final [16650465454](https://github.com/Keryas777/world-conquest/actions/runs/49052343322/artifacts/16650465454), nommé `global-frontier-phase13-complete`, pèse 71 432 550 octets (SHA-256 ZIP `afa6e38b888630666d6d70585f2c7f57fa49daf7190a65da705fde7e8b76da2e`). Son archive est valide et contient 23 fichiers : le viewer, les données et manifestes, les deux inventaires de villes, le graphe expérimental et les couches de diagnostic. Le HTML autonome `phase13-standalone.html` fait 110 523 135 octets (SHA-256 `ee3c80a459ccfe6c7ef0ec77980862eccfdc5e4c990129b361e2d983ceec7cc3`).

Toutes les étapes de publication sont restées ignorées dans ce workflow de PR. Le viewer n’a donc pas été publié et aucune donnée de production n’a été remplacée. La PR #71 reste ouverte, en brouillon et non fusionnée. La seule étape restante pour un accès direct depuis Safari est l’autorisation de créer une prévisualisation isolée protégée par Cloudflare Access.


## Prévisualisation privée — point de reprise du 14 décembre 2026

### Résultats géographiques et viewer

- La PR #71 reste ouverte, en brouillon et non fusionnée. Le HEAD vérifié est `e9e9a6855686014961016b2ffbcd1da6716ba111`.
- Le run viewer-only #49052852986 a réussi, y compris le contrôle mobile Playwright WebKit. Il a réutilisé les données Phase 1.3 ; aucune reconstruction géographique n’a été relancée.
- L’artefact `global-frontier-phase13-complete` (ID GitHub Actions `16650705162`) a été téléchargé. Son SHA-256 est `b8c3ff66eeccd00395c7ed10c72b5a643c029bc94e352efc43d229bd8aff64c7`, identique à la référence fournie.
- L’archive contient le viewer externe `index.html` et les couches utilisées par le paquet autonome. La version autonome fait 110 523 135 octets. L’inspection et la compression exploratoire portent uniquement sur les fichiers déjà validés de cet artefact ; aucune cellule ni géométrie n’a été recalculée ou corrigée.

### Inspection Cloudflare en lecture seule

- L’inspection a utilisé le compte Cloudflare principal. Aucune ressource n’a été créée, modifiée ou supprimée, aucun abonnement n’a été changé.
- Aucun Worker, projet Pages, domaine ou application Access dédié à World Conquest n’existe. Le compte dispose d’un sous-domaine `workers.dev`.
- Les ressources Pages et Access présentes appartiennent à d’autres projets ; elles ne seront pas réutilisées. Aucune zone personnalisée n’est configurée.
- La documentation Cloudflare actuelle confirme qu’Access peut protéger un Worker individuel sur son URL `workers.dev`, ses versions et ses URL de prévisualisation. Les Static Assets permettent une distribution multi-fichiers sans base de données ni API métier supplémentaire.

### Blocage et reprise exacte

- L’adresse autorisée du brief est restée sous forme de placeholder. L’adresse de la session Cloudflare n’a pas été utilisée comme substitut. L’application Access n’est donc pas configurée et aucune donnée géographique n’a été publiée.
- Prochaine étape après confirmation de l’adresse exacte : créer un Worker dédié `world-conquest-preview`, appliquer à toutes ses URL une règle Access limitée à cette seule adresse, vérifier d’abord le refus anonyme, puis téléverser les fichiers comprimés issus exclusivement de l’artefact vérifié.
- Après publication, contrôler les réponses HTTP et le chargement authentifié dans le viewer. En cas d’échec de la protection, retirer ou ne pas joindre les fichiers géographiques au déploiement.


## Prévisualisation Cloudflare — checkpoint de distribution du 14 décembre 2026

### Source et périmètre

- La préparation réutilise exclusivement l’artefact déjà qualifié `global-frontier-phase13-complete`, Actions `16650705162`, SHA-256 ZIP `b8c3ff66eeccd00395c7ed10c72b5a643c029bc94e352efc43d229bd8aff64c7`.
- Le graphe publié conserve les 9 895 cellules et les 243 territoires. La source `index.html` conserve le blob Git `0f3c55fb5f4f7beec3a5997f90c8f6b9897960f1`. Les entrées de manifeste et les empreintes SHA-256 sont contrôlées avant compression.
- Aucun calcul géographique, aucune reconstruction, aucune correction de frontière et aucune nouvelle validation géographique n’ont été exécutés.

### Paquet statique prévu

- Le script `tools/CitySelection/package-global-frontier-cloudflare.cjs` prépare un `index.html` multi-fichiers et onze couches JSON/GeoJSON indépendantes, aux noms attendus par le viewer.
- Les onze couches totalisent 111 753 671 octets non comprimés et 34 850 140 octets après gzip niveau 9. La plus grosse couche est `global-frontier-inspection-territories.geojson` à 16 332 606 octets comprimés ; chacune reste sous la limite de 25 MiB par fichier.
- Les onze couches passent le contrôle gzip/dégzip octet pour octet. Le manifeste confirme 9 décimales de précision, 9 895 cellules et 243 territoires. La page HTML n’est pas modifiée et les grandes données restent chargées à la demande par le viewer.
- Le test mobile existant a été étendu pour charger le paquet compressé dans WebKit, contrôler les types MIME, `Content-Encoding`, les en-têtes de cache, le chargement différé du panneau et du graphe expérimental, les fonctionnalités du viewer et les erreurs JavaScript. Au moment de ce checkpoint, sa qualification CI restait à exécuter ; elle a ensuite réussi au run #49413430213, consigné plus bas.

### Infrastructure et sécurité Cloudflare

- L’inventaire en lecture seule n’a trouvé aucune ressource Worker, Pages, domaine ou Access World Conquest à réutiliser. Les ressources recensées appartiennent à d’autres projets et ne sont pas touchées.
- La structure de déploiement préparée utilise le Worker statique dédié `world-conquest-preview`, `workers.dev` comme seule URL, les URL de prévisualisation désactivées, aucun domaine personnalisé, aucun routage, aucune base de données, aucun bucket et aucune API métier.
- Les couches sont envoyées comme octets gzip sous leurs URL `.json`/`.geojson` habituelles, avec les en-têtes `Content-Encoding`, `Vary`, les types MIME explicites, la protection contre le sniffing et une revalidation privée. Les assets statiques correspondants ne passent pas par l’exécution Worker ; les URL absentes donnent un 404.
- Cloudflare documente les requêtes de Static Assets comme gratuites et illimitées, sans frais additionnels de stockage. Aucun abonnement, produit payant ou changement de facturation n’a été demandé. Les endpoints de lecture du profil/abonnement de facturation ne sont pas autorisés à cette session ; leur état n’est donc pas revendiqué.
- Le Worker devra rester sans URL publique pendant la création. Une politique Access de portée Worker autorisant une seule adresse confirmée sera appliquée avant l’activation de `workers.dev` et avant l’envoi des données. Les tests anonymes couvriront `/`, `/voronoi-graph.json` et une couche `.geojson` directement.

### État sauvegardé et reprise exacte

- Une vérification locale du paquet a réussi : onze gzip réversibles, empreintes des entrées cohérentes, taille par fichier sous la limite et viewer multi-fichiers source identifié. La vérification JavaScript locale (`node --check`) passe pour le script de paquet et le test mobile.
- Le test mobile local a validé ses contrôles préalables de données, mais n’a pas pu lancer le navigateur : l’exécutable WebKit Playwright n’est pas installé dans cet environnement. La CI existante installe WebKit avant de lancer ce test ; sa nouvelle qualification reste la vérification comportementale requise.
- Le premier run de préparation `49412831272` a réutilisé l’artefact complet, passé le contrôle JavaScript et le build Release sans lancer de calcul géographique. WebKit a ouvert le viewer, chargé et décodé les couches Phase 1.3 jusqu’au panneau de métadonnées, puis le test a échoué sur un seuil incorrect : il comptait seulement les six fichiers `inspection-*` et omettait les deux inventaires `city-mask-inventory-*`, pourtant chargés. Aucun paquet Cloudflare n’a été téléversé par ce run. Le contrôle a été corrigé pour exiger les huit chemins précis avant de poursuivre les tests mobiles.
- Aucun Worker, domaine ou Access application n’a encore été créé ; aucun fichier géographique n’a été téléversé. Aucun secret n’a été ajouté à GitHub.
- L’adresse fournie pour la règle Access reste un placeholder. Ne pas la remplacer par l’adresse du profil Cloudflare.
- Au moment de ce checkpoint, le point de reprise était la publication sur la branche puis l’attente du test viewer-only. Cette étape est terminée ; la suite reste l’application et la vérification d’Access après réception de l’adresse exacte. La PR #71 doit rester ouverte, en brouillon et non fusionnée.

### Run viewer-only #49413430213 — paquet et WebKit qualifiés

- Le run [49413430213](https://github.com/Keryas777/world-conquest/actions/runs/49413430213), commit `cca49b9ebe9881de0fae1c11e81e0c19590709f9`, a réutilisé l’artefact de Phase 1.3 déjà qualifié. Build Release et vérification JavaScript réussis ; reconstruction mondiale, qualification géographique, diagnostics ciblés et expérience complète ignorés.
- Le test Playwright WebKit a réussi avec le paquet multi-fichiers compressé. Sur le profil iPhone 13 WebKit, il vérifie les huit fichiers du panneau chargés à l’ouverture, le chargement différé du graphe expérimental au choix de sa couche, `Content-Encoding: gzip`, les types `application/json` et `application/geo+json`, la revalidation privée, la page racine `index.html` en `no-store`, ainsi que comparaison avant/après, couches indépendantes, recherche de Douala, d’Abū Mūsá et des territoires, anomalies, adjacences, zoom, déplacement, pincement et absence d’erreurs JavaScript.
- L’artefact privé `global-frontier-preview-cloudflare` est l’ID `16817694122`, taille ZIP 34 868 951 octets, SHA-256 ZIP `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`. Il contient les douze fichiers préparés pour l’upload statique. L’artefact de viewer complet est l’ID `16818868096`, SHA-256 ZIP `b10df80f90654cd8cb1f805dbecec45571de133f63d351d9ff479fb229cc1a7a`.
- Le paquet a été construit depuis les sources vérifiées de l’artefact d’origine ; les empreintes d’entrée et le SHA du graphe concordent. Les 9 895 cellules, les 243 territoires et la précision géométrique à neuf décimales sont préservés.

### État après la qualification

- Le code et le test sont vérifiés, mais cette étape sert uniquement la simulation HTTP locale du test WebKit : elle ne constitue pas un contrôle des réponses d’un Worker Cloudflare déployé.
- Aucun Worker, aucune application Access et aucun domaine n’ont été créés. Aucun octet géographique n’a été publié sur Cloudflare. Aucun abonnement ou autre produit n’a été activé.
- Le déploiement reste bloqué sur l’adresse exacte à placer dans la politique Access. Après réception, appliquer une règle de portée Worker limitée à cette adresse, vérifier les refus anonymes sur la racine et deux fichiers géographiques, puis seulement mettre en ligne l’artefact `16817694122`. Réaliser ensuite le contrôle authentifié dans Safari et consigner l’URL et la référence du déploiement.

Références Cloudflare utilisées pour la suite : [protection Access d’un Worker](https://developers.cloudflare.com/workers/configuration/cloudflare-access/), [distribution et coût des Static Assets](https://developers.cloudflare.com/workers/static-assets/billing-and-limitations/), [en-têtes des assets](https://developers.cloudflare.com/workers/static-assets/headers/), [upload direct](https://developers.cloudflare.com/workers/static-assets/direct-upload/) et [tarifs Zero Trust](https://www.cloudflare.com/plans/zero-trust-services/).


## Publication privée du viewer — 17 décembre 2026

La publication du viewer de contrôle de la phase 1.3 est active. La PR #71 reste ouverte en brouillon et non fusionnée. Aucun calcul géographique n’a été relancé.

### Artefact et déploiement

- Artefact qualifié `16817694122` de la campagne existante.
- SHA-256 de l’archive ZIP `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`.
- Test ZIP réussi. Les 12 fichiers ont été comparés octet par octet aux fichiers extraits. Les données gzip ont également passé la vérification de décompression.
- Le connecteur limite les requêtes à 4 Mio. Les fichiers volumineux ont été découpés en fragments de 1 500 000 octets au maximum. La concaténation locale de chaque fichier a été comparée à l’original. Les 33 assets ont été acceptés par Cloudflare avec un jeton de fin d’envoi.
- Le Worker existant `world-conquest-preview` reconstitue les fichiers à la lecture. Son modèle est consigné dans `cloudflare/world-conquest-preview/worker.js`. Les trois valeurs d’authentification doivent être renseignées depuis la configuration privée avant déploiement.
- Déploiement Cloudflare `e6506566-50cc-4aef-bd07-a68cec77cb27`, version `39f629d4-f3e2-41d3-a461-8169067db3be` à 100 %.
- [Viewer privé](https://world-conquest-preview.deliriousfan7.workers.dev/).

### Protection et vérifications

- Application Access existante `afa4985f-4323-4d88-a9c8-bf8732e999d2`, associée au Worker. Politique `cc285c01-a843-44ca-b80b-c1c19201ab1e` limitée à l’adresse confirmée par le propriétaire. One-Time PIN est le seul fournisseur autorisé. L’adresse n’est pas reproduite dans ce journal.
- Les URL de prévisualisation sont désactivées. Aucun domaine personnalisé n’a été retourné pour ce Worker. Le code limite également l’hôte accepté.
- Avant l’envoi géographique, le diagnostic a vérifié la signature du jeton, son émetteur, son audience, sa durée et l’identité autorisée. Les essais internes avec jeton absent ou falsifié ont été refusés.
- Le Worker s’exécute avant les assets et vérifie le jeton signé avant de servir un fichier. Une navigation directe vers un fragment interne a renvoyé « Not found ». Les réponses utilisent un cache privé sans stockage.
- Le navigateur a chargé le viewer, ouvert le panneau de contrôle géographique et activé les cellules publiées. Le panneau affiche 9 895 cellules et 243/243 territoires. La session Access existante a suffi. Une nouvelle saisie de PIN n’a pas été testée.
- Les commandes de comparaison historiques de la barre supérieure restent désactivées avec cet artefact, qui ne contient pas les fichiers de résultats historiques correspondants. Le panneau de contrôle de la phase 1.3 est disponible.

### Coût et périmètre

Aucun abonnement ni produit payant n’a été activé. Les assets statiques sont gratuits selon la documentation Cloudflare, tandis que les invocations du Worker suivent le forfait du compte. La lecture des abonnements a été refusée par l’API avec HTTP 403. Le forfait et la facturation effective n’ont donc pas pu être vérifiés indépendamment. Aucun réglage d’un autre projet n’a été modifié.


## Viewer mobile et performances — 19 décembre 2026

La validation physique ergonomique du 19 décembre a été refusée. La refonte du viewer conserve la PR #71 en brouillon, le Worker privé, son URL, Access et les données de l’artefact `16817694122`. SHA-256 de l’archive `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`. Aucun calcul géographique n’a été relancé.

### Corrections

- Panneau inférieur escamotable, commandes principales compactes, mode cartographique plein écran, métadonnées et diagnostics repliés.
- Les panneaux et les préréglages conservent le centre, le zoom et les sélections. Le retour au monde est explicite. Le bandeau indique les couches affichées.
- Préréglages pour la carte originale, les masques avant et corrigés, la reconstruction B, B avec cellules régénérées et les anomalies. Les couches manuelles restent disponibles. Les comparaisons historiques sans données sont signalées indisponibles.
- Les surfaces très faibles utilisent une notation scientifique si l’arrondi les masquerait. Les contours territoriaux et cellulaires ont des styles distincts.
- Instrumentation du rendu, index spatial, exclusion des éléments hors champ, chemins graphiques mis en cache et niveaux de détail à l’écran. Un cache raster avec marge accompagne les gestes, puis le rendu détaillé est restauré après leur arrêt. Les coordonnées canoniques restent intactes.

### Qualification

Tests WebKit mobile sur 320×568, 375×667, 390×844, 430×932 et 844×390. Les tests couvrent les couches, la fermeture et la réouverture, la comparaison au même cadrage, les filtres et la sélection, le plein écran, le pincement, le déplacement, l’absence de débordement horizontal et l’exclusion hors écran. Ils ne mesurent pas un iPhone physique.

Le benchmark local compare les mêmes séquences de 24 images sur WebKit émulé, profil iPhone 13, 390×844. Les durées de rendu JavaScript incluent les appels Canvas et ne mesurent pas le temps GPU. Les intervalles incluent la planification du navigateur. Les valeurs sont sensibles à la charge de la machine.

| Scénario WebKit émulé | FPS avant | FPS après | Rendu JS moyen avant / après | Intervalle p95 avant / après |
| --- | ---: | ---: | ---: | ---: |
| Masques, déplacement | 5,3 | 60,3 | 116,0 / 0,17 ms | 239 / 24 ms |
| Masques, zoom | 5,6 | 38,5 | 113,5 / 2,75 ms | 254 / 80 ms |
| B et cellules, déplacement | 1,9 | 53,5 | 257,4 / 0,08 ms | 652 / 29 ms |
| B et cellules, zoom | 2,1 | 36,7 | 250,2 / 5,25 ms | 608 / 65 ms |

La version précédente redessinait les couches à chaque mouvement. Le rendu optimisé réutilise le cache raster pendant les gestes et rafraîchit les géométries visibles à la stabilisation ou lorsque le cache ne couvre plus la vue. Pour B avec cellules, l’échantillon de vue complète passe de 11 127 géométries et 1 638 431 sommets à 6 067 géométries et 75 356 sommets graphiques. Les deux mesures comptent les géométries réellement parcourues par chaque moteur, avec une marge de cache pour le nouveau. Les chiffres de mémoire du tas ne sont pas exposés par ce WebKit. Les performances GPU et l’iPhone physique restent à mesurer.

### Enseignements pour Godot et C#

- Conserver les données canoniques séparées des représentations graphiques.
- Découper les géométries en régions spatiales et ne soumettre que les éléments visibles.
- Préparer les maillages et niveaux de détail hors des interactions. Réutiliser les ressources graphiques et regrouper les tracés compatibles.
- Mesurer séparément le temps du thread principal, le temps GPU, les appels de dessin et la mémoire sur appareil. Vérifier les frontières et les anomalies à la résolution de diagnostic.

### Publication privée

Le déploiement Cloudflare `33b43468-6545-4c36-9a80-f111b9dd7507` utilise la version `bd42bbfa-024a-4739-b4b0-cc904547b3c8` à 100 % sur le Worker existant. Seul l’HTML a été envoyé. Les 32 autres fragments de données ont été réutilisés. Identifiant d’upload Cloudflare du nouvel HTML `c7a387c0e6bffa5201de3dd86cd469c4`.

L’application Access existante conserve une seule identité autorisée et One-Time PIN comme seul fournisseur. Les prévisualisations restent désactivées. Le navigateur sans session a atteint la page de connexion Cloudflare Access. Aucun produit payant n’a été activé. La lecture du forfait reste indisponible avec les permissions du connecteur.

### Contrôle physique à effectuer

Ouvrir le viewer privé dans Safari sur iPhone et saisir le PIN reçu par e-mail. Sélectionner B avec cellules régénérées, fermer puis rouvrir le panneau et vérifier que le cadrage et les couches persistent. Basculer avant/après au même endroit, essayer le pincement et le déplacement, puis ouvrir les diagnostics et le volet de performances. Relever les FPS et les ralentissements sur une vue mondiale et une vue locale. La cible proposée est 60 FPS, avec 30 FPS comme minimum acceptable. La validation physique reste à obtenir.

### Résultat de la CI après publication

Le [run 50554098611](https://github.com/Keryas777/world-conquest/actions/runs/50554098611) a réussi pour le commit `efe24c31445218fb00c0f8aa8ecb99f381158de8`. Les tests WebKit mobiles et la préparation du paquet ont réussi. Les étapes de reconstruction et de qualification géographique ont été ignorées. La PR #71 reste ouverte en brouillon et non fusionnée.

La vérification fonctionnelle authentifiée du déploiement reste à terminer après saisie du PIN. La qualification sur iPhone physique reste à effectuer.


## Phase 1.4 — qualification ciblée du 23 décembre 2026

# Qualification géographique 1.4

## État et méthode

Analyse ciblée des artefacts de la phase 1.3, sans relancer la reconstruction mondiale. La base analysée compte 243 territoires et 9 895 cellules, toutes valides et non vides dans le contrôle indépendant Shapely. Les géométries canoniques et les données de production restent inchangées.

Le graphe source a été vérifié par SHA-256. Les contacts et intersections ont été mesurés sur les géométries exportées. Le code historique découpe chaque cellule par son masque puis prépare le GeoJSON à neuf décimales, avec des possibilités de réparation ou de conservation de la précision initiale. Les états intermédiaires nécessaires pour attribuer chaque défaut à une étape précise ne sont pas disponibles.

## Adjacences

| Contrôle | Résultat |
| --- | --- |
| Territoires | 341 arêtes historiques, 322 contacts linéaires corrigés, 19 écarts |
| Cellules | 26 561 arêtes historiques, 26 177 contacts linéaires exacts, 292 admis par tolérance, 92 perdus, aucun ajouté |
| 19 écarts territoriaux | 5 contacts présents sur le masque initial puis retirés, 14 arêtes historiques sans contact exact sur le masque initial |
| 92 écarts cellulaires | 69 lignes source absentes d’au moins un masque corrigé, 22 contacts source ponctuels ou courts, 1 ligne source encore présente dans les deux masques à examiner |
| 292 contacts tolérés | 206 intersections multipoints, 54 points et 32 contacts disjoints. Aucun contact linéaire exact supérieur au seuil du contrôle |

Les 19 écarts et les 92 contacts sont documentés individuellement. Les 292 contacts passent le test historique des tampons, qui peut accepter des contacts ponctuels. Les contacts géométriques ne déterminent pas les déplacements autorisés en jeu. Les décisions territoriales et la définition fonctionnelle des frontières doivent être validées séparément.

## Anneaux

Les 7 anneaux de l’union des masques correspondent spatialement à 7 des 1 577 anneaux de l’union des cellules. Les 1 570 anneaux supplémentaires ont leur point représentatif dans un masque corrigé. Leur surface diagnostique cumulée est de 152,79 m², avec une médiane de 0,046 m² et un maximum de 1,250 m². L’identité de surface globale C# donne un écart de 153,75 m² avec sa propre méthode. Les deux mesures ne sont pas strictement interchangeables.

Les 1 570 anneaux respectent une enveloppe géométrique compatible avec la grille de neuf décimales. Cette compatibilité ne prouve pas une cause unique. Les anneaux ont 3 cellules proches dans 1 521 cas et 4 dans 49 cas. La répartition par zones de longitude et hémisphère figure dans le bilan privé. Le découpage indépendant, l’arrondi, les réparations locales et l’union restent des étapes à instrumenter pour établir la cause de chaque résidu.

## Chevauchements

Les 2 360 intersections interterritoriales positives représentent 156,19 m² cumulés avec la mesure sphérique indépendante. Médiane 0,0312 m², 90e percentile 0,1689 m², 99e percentile 0,5462 m², maximum 0,8993 m². Pour 2 340 paires, le chevauchement n’est pas soutenu par un chevauchement commun des deux masques exportés. Les 20 autres présentent une intersection partielle avec les masques. Le cumul de la partie commune aux deux masques est inférieur à 0,000003 m², à la précision de l’overlay local.

Un essai de nœudage commun sur les 20 plus grands chevauchements et 40 autres paires donne 60 résultats valides et sans intersection surfacique mesurée. La différence symétrique cumulée des unions locales atteint 19,55 m². Les résultats ne prouvent pas la stabilité avec les cellules voisines. Un essai distinct sur 20 anneaux réduit le manque local cumulé de 16,33 à 1,05 m², avec 17,40 m² de changement d’union. Il reste des résidus. Aucune correction n’a été adoptée.

La piste à poursuivre consiste à construire un réseau partagé, découper les faces une seule fois, attribuer chaque face à une cellule puis sérialiser les frontières communes une seule fois. Avant toute adoption, vérifier les surfaces, les adjacences, les voisins et les résultats après aller-retour sur une région complète. Une précision plus grossière appliquée séparément aux cellules ne résout pas le problème.

## Villes

L’inventaire contient 373 villes hors de leur masque attendu, dont 67 dans un autre masque et 8 à plus de 10 km. Deux villes appartiennent aux deux groupes. Les 373 coordonnées concordent avec le graphe source. Le fichier privé cities.jsonl conserve territoryCode et ownerCode et indique les autres masques, la distance et les pistes d’examen.

Les catégories de travail sont des candidates et ne constituent pas une preuve d’erreur d’affectation ou de contestation. Les huit cas éloignés et les 67 cas couverts par un autre masque nécessitent une vérification des sources cartographiques et des coordonnées. Les cas de littoral, d’île absente ou de précision des sources doivent être confirmés avant toute modification. Aucune ville, affectation ou quota n’a été modifié. Une décision humaine est indispensable pour les cas géopolitiques.

## Proposition pour la spécification vivante

Ajouter une section de qualification expérimentale indiquant que les géométries de phase 1.3 restent la référence de comparaison, que l’adjacence fonctionnelle est à définir et que la correction par réseau partagé reste à qualifier. Conserver les décisions de frontières contestées et de quotas au statut À TRANCHER. Soumettre cette proposition à validation avant modification des règles validées.

## Décisions restantes

Valider les corrections territoriales qui retirent des contacts historiques, examiner la ligne cellulaire encore présente dans les deux masques et décider des cas géopolitiques et de villes. Obtenir les états intermédiaires ou une instrumentation ciblée pour séparer les causes d’arrondi, de découpage et d’union. La base n’est pas déclarée définitivement qualifiée tant que ces points restent ouverts.


### Viewer et contrôles

Le mode Anomalies affiche un fond territorial discret. La comparaison rapide conserve la sélection et le cadrage pendant le basculement des masques. Les tests WebKit mobiles locaux ont réussi sur cinq dimensions, y compris la sélection et la conservation du cadrage. La validation sur iPhone physique de cette modification reste à effectuer. Aucune géométrie n’a été modifiée.

### Publication privée et qualification de l’interface

Le [run 51201205330](https://github.com/Keryas777/world-conquest/actions/runs/51201205330) a réussi pour `65e2873ffd96044973188202b4cbf01f23f6fbe6`. La compilation et le contrôle JavaScript ont réussi. Les tests WebKit mobiles ont réussi sur cinq dimensions et le paquet compressé a été produit. Les étapes de reconstruction et de qualification géographique globale ont été ignorées.

Le Worker privé existant a été mis à jour avec la page de ce commit et les couches compressées déjà qualifiées de l’artefact 16817694122. Le déploiement `b12349ba-fd7a-45f0-b2b7-9647d38f9b3c` sert la version `8dae31ca-4077-4beb-b9df-a51bfc32a720` à 100 %. Seule la page HTML était absente du stockage d’actifs. Les 32 autres fragments ont été réutilisés. Aucun produit payant n’a été activé.

L’application Access existante conserve le code à usage unique et une seule adresse autorisée. Les URL de prévisualisation restent désactivées. Le navigateur a affiché la page de connexion privée. Le contrôle fonctionnel authentifié reste à confirmer.

### Politique proposée pour les villes

Conserver les identifiants, les coordonnées, territoryCode et ownerCode. Vérifier d’abord la concordance avec la source de ville, puis la couverture par les composantes du masque attendu et des autres masques. Examiner les sources cartographiques locales en cas de décalage. Classer séparément les problèmes de résolution, les cas côtiers et les décisions territoriales. Toute réaffectation ou modification de quota exige une validation humaine. Les huit fiches éloignées ont été comparées à GeoNames et concordent avec les coordonnées sources. Deux de ces cas sont couverts par un autre masque. Les 67 cas couverts par un autre masque restent à examiner.

L’audit détaillé privé conserve les résultats par cas, les sources et les essais. L’archive SHA-256 est `3b3dc849e6c2bf41beb98b83787ad89875a3027b2eda4575f00cdde8a7d59c00`. Les données canoniques restent inchangées. La PR demeure ouverte en brouillon.

### Correction du filtre après contrôle authentifié

Le contrôle authentifié a confirmé le chargement du viewer privé, le fond des anomalies et le basculement avant/après à cadrage constant. Il a révélé que le filtre de catégorie se réinitialisait au rafraîchissement de la liste. La catégorie sélectionnée est désormais conservée. Le test vérifie les 746 entrées avant/après de la catégorie des villes, en plus de la conservation de la sélection et du cadrage. Les cinq formats WebKit locaux ont réussi.

Le [run 51202906312](https://github.com/Keryas777/world-conquest/actions/runs/51202906312) a également réussi pour le commit `e64030a990f5033a99a742893ce292fca1eb259c`, sans reconstruction géographique. La correction du filtre fait l’objet d’une nouvelle qualification du viewer.

### Publication finale du filtre

Le [run 51204348611](https://github.com/Keryas777/world-conquest/actions/runs/51204348611) a réussi pour `f8048e2d176824bd260037c73ea45e5215dea9c3`. La reconstruction et la qualification géographique globale ont été ignorées. Le déploiement Cloudflare `79d7ecf7-f6be-425a-aef0-cb66da48975f` sert la version `ef1ab46d-f12b-4ce1-ad93-bb6315afae58` à 100 %. Le contrôle authentifié a confirmé le fond territorial et la conservation du filtre des villes avec 746 entrées avant/après. Le budget reste de 0 €, les aperçus sont désactivés et la politique Access est inchangée.


## Phase 1.5 — préparation des arbitrages (28 décembre 2026)

### Statut des décisions

Aucune règle VALIDÉE n’est modifiée. Les sept propositions restent **À DISCUTER** : B comme référence non simplifiée; le graphe terrestre exact à 26 177 arêtes; l’acceptation provisoire des résidus; la séparation éventuelle source/germe/point fonctionnel; Kafia Kingi SD/SS; Dzhankoy XC/UA; Abū Músá IR/AE. Le rapport de décision détaillé a été préparé séparément dans ChatGPT Library sous `WORLD_CONQUEST_PHASE_1_5_DECISION_REPORT.md`.

### Résultats réutilisés, sans recalcul

- B égale topologiquement 243/243 masques corrigés expérimentaux avec aire gagnée/perdue nulle. Le candidat cellule conserve 9 895 IDs sur 9 895 et 243 territoires; 0 cellule vide et 0 géométrie invalide après sérialisation. L’ID 2232593 était invalide dans la source et est valide dans la sortie. Les données publiées n’ont pas changé.
- Graphe candidat : 26 177 arêtes exactes / 52 354 arcs symétriques; 215 composantes, 143 cellules isolées, toutes classées îles, îlots, archipels ou microterritoires. Aucune cellule continentale isolée inexpliquée n’apparaît dans l’inventaire. Pas de connexion maritime incluse.
- Des 92 arêtes historiques non retrouvées : 69 associées aux changements expérimentaux de masque/répartition; 22 contacts ponctuels ou très courts; un contact linéaire séparé par la partition des cellules (secteur Bandar-e Lengeh / Abū Músá). 63 paires gardent un chemin alternatif; 29 n’en ont pas et sont les cas à vérifier avant adoption. Les 292 tolérances restent hors du graphe exact : 206 MultiPoint, 54 Point, 32 sans intersection exacte. Les masques ont 322 paires territoriales exactes contre 341 historiques, soit 19 différences (14 sans contact exact de masque de base; cinq paires touchées par les corrections expérimentales AE/IR, AL/RS, GB/IO, GB/SH et NO/SJ).
- Résidus : 1 570 anneaux supplémentaires, 152,792 m² cumulés, maximum 1,2495 m²; 2 360 micro-chevauchements interterritoriaux, 156,193 m², maximum 0,8993 m². L’origine exacte n’est pas prouvée pour chaque cas. Aucun traitement mondial. Le comportement futur du hit-test/conquête n’a pas été démontré dans un moteur de jeu.
- 373 villes sont toujours hors du masque attendu; 67 couvertes par un autre masque, 8 à plus de 10 km et deux dans les deux classes. Les six cas éloignés instruits uniquement : La Aguada (80,454 km), Nukunonu (71,961), Neft Daşları (19,297), Kōzushima (18,410), Maniitsoq (12,842) et Sapa (10,009). Aucun germe, owner, code ou quota ne change.

### Recommandations préparatoires

- Garder B comme candidat non simplifié en lecture seule. Pas de référence canonique figée avant arbitrages et vérification fonctionnelle.
- Ne pas considérer les contacts ponctuels comme connexions terrestres par défaut. Ne pas créer de liaison synthétique. Garder les 29 paires sans autre chemin pour qualification ciblée.
- Pour un futur hit-test, départage déterministe proposé par profondeur intérieure puis cellId stable; aucune attribution si aucun polygone ne contient le point. Une unité conserve son cellId et suit le graphe.
- Préférer, comme architecture future, un point fonctionnel intérieur dérivé distinct du germe et de la coordonnée source lorsque la simulation en a besoin. Pas de calcul maintenant.
- Phase 2 préparée mais non engagée : frontière partagée construite une seule fois; mesures séparées pour terres, côtes/îles, reconstruction cellulaire et LOD graphique; comparaison Référence 40, Référence 85, Angles protégés, Adaptatif sans choix définitif. Pour Godot/C#, protocole ultérieur sur appareil physique, scène statique puis charges dynamiques séparées; 60 FPS cible et 30 FPS minimum restent des objectifs.

### État vérifié

La PR #71 était ouverte, brouillon et non fusionnée à la vérification; branche `work/world-frontier-finalization`, tête vérifiée `bf75e86083f7cb032c221eb940eb8edfa83a2401`. CI viewer-only #51821395141 réussie. Aucun run push pour ce SHA et aucun lancement géographique dans cette phase. Artefact réutilisé #16817694122, 34 868 951 octets; test ZIP réussi; SHA-256 `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`. Le SHA de branche dans le manifeste d’inspection est plus ancien (`d13c3a7bcf67db9adfef5c4bf284e6d26b0f853e`); le graphe extrait correspond bien au SHA source du manifeste.

Cloudflare n’a pas changé : déploiement `79d7ecf7-f6be-425a-aef0-cb66da48975f`, version `ef1ab46d-f12b-4ce1-ad93-bb6315afae58` à 100 %; app Access existante, règle à l’adresse autorisée, IdP `onetimepin`, prévisualisations désactivées. URL inchangée : https://world-conquest-preview.deliriousfan7.workers.dev. Aucun nouvel upload, produit payant, changement d’autre projet, test moteur ou contrôle iPhone physique n’a été réalisé dans cette phase. Aucun frais/produit additionnel n’a été activé; l’état du plan/facturation effective n’est pas exposé à la session API.

Le dépôt de production, la PR et les géométries restent inchangés par cette qualification. Pas de reconstruction, correction de villes, modification de quotas, simplification ou fusion.


## Phase 2.1 — décisions du propriétaire du 29 décembre 2026

Le présent addendum remplace les statuts de décision de la section Phase 1.5 ci-dessus; il conserve ses mesures et son historique. Il ne valide ni une géométrie de production ni un algorithme définitif de simplification.

| Décision | Statut | Portée |
|---|---|---|
| D-01 — Reconstruction B | **VALIDÉE comme référence de développement non simplifiée** | Candidat de travail exploitable. Les géométries restent expérimentales et remplaçables. |
| D-02 — Graphe terrestre à 26 177 arêtes exactes | **VALIDÉ sous réserve** | Les 22 contacts ponctuels ou très courts restent à qualifier individuellement. Les 292 contacts uniquement tolérés restent exclus; les connexions historiques non terrestres ne sont pas réintroduites. |
| D-03 — Résidus numériques | **VALIDÉS comme résidus acceptés** | 1 570 trous supplémentaires, 152,792 m² cumulés, maximum 1,2495 m²; 2 360 micro-chevauchements, 156,193 m² cumulés, maximum 0,8993 m². Aucune correction mondiale n’est justifiée uniquement pour annuler ces compteurs. |
| D-04 — Position des villes | **À DISCUTER** | Les coordonnées sources et les germes restent inchangés pendant les essais. Aucun point fonctionnel distinct ni correction de germe n’est adopté. |
| D-05 — Kafia Kingi | **VALIDÉE** | `territoryCode = SD`; `ownerCode = SS`. Convention propre à World Conquest. |
| D-06 — Dzhankoy | **VALIDÉE** | `territoryCode = XC`; `ownerCode = UA`. Convention propre à World Conquest. |
| D-07 — Abū Músá | **VALIDÉE** | `territoryCode = IR`; `ownerCode = AE`. Convention propre à World Conquest. |

D-05 à D-07 décrivent des conventions de données et de gameplay propres au jeu. Elles ne reconnaissent pas une souveraineté réelle et ne fixent pas une règle universelle pour d’autres territoires contestés. Leur application ne change pas la formule des quotas et ne déclenche pas une nouvelle sélection de villes. Les variations d’effectifs effectifs par territoire doivent être mesurées à partir des identifiants de cellules conservés.

### Écart historique de comptage

L’écart entre les instantanés à 9 894 et 9 895 cellules provient de la sélection vivante de GeoNames et de l’évolution du quota théorique de l’Arabie saoudite entre les instantanés du 5 et du 14 septembre : 105 puis 106 villes. La cellule supplémentaire est Al-Juwain, GeoNames 13157454 (17,53756° N, 42,85038° E; population 3 500). L’ancien instantané n’ayant pas été conservé, cette explication s’appuie sur les historiques et exports documentés. Le nombre de cellules n’est pas une constante immuable du game design.

### Démarrage expérimental de la simplification

La simplification mondiale est autorisée à titre expérimental à partir de B. Les quatre variantes à comparer restent Référence 40, Référence 85, Angles protégés et Adaptatif; Adaptatif est prioritaire pour l’expérimentation, sans être adopté comme méthode définitive. Les essais doivent reconstruire les surfaces territoriales et les cellules, comparer les adjacences et rapporter séparément les coûts géométriques, visuels et de rendu. La géométrie de référence, la géométrie simplifiée, le graphe logique et les propriétaires dynamiques restent des couches distinctes.

Les décisions D-01, D-02, D-03, D-05, D-06 et D-07 ne sont plus « À DISCUTER ». D-02 demeure conditionnelle aux contacts courts; D-04 demeure ouverte. Toute adoption en production, fusion de la PR #71, changement de règle de gameplay ou dépense exige toujours une décision séparée.


## Phase 2.1 — reprise instrumentée après le run 52505959916

Le run GitHub Actions **52505959916** s’est terminé en échec au délai de 60 minutes (job **162439949427**). Il a néanmoins produit un checkpoint partiel, téléchargeable depuis [l’artefact 18142722032](https://github.com/Keryas777/world-conquest/actions/runs/52505959916/artifacts/18142722032), SHA-256 `ee35c7194618afa9097b94ceeab4f323fd69ff61a09b09fd8a9e0d2fe69971e4`. Ce checkpoint contient 9 895 cellules Adaptatif, mais son statut est `geometry-built-metrics-pending` et `topologyValidated=false` : il ne qualifie donc aucune variante.

Constats observés dans les journaux :

- La polygonisation Adaptatif initiale ne reconstruisait que 186/243 territoires, puis 187/243 après reprise locale. Les autres territoires étaient en repli sur B.
- Le clipping des 9 895 cellules s’est terminé. L’audit d’adjacence retournait 26 468 paires, contre 26 177 dans le graphe candidat exact. Le comparateur ajoutait un buffer de tolérance et pouvait donc réintroduire des contacts tolérés exclus du candidat.
- Une opération d’intersection multi-polygones a ensuite occupé environ 45 minutes sans nouveau journal, puis le pas a atteint son délai. La cause la plus probable dans le code était l’intersection globale des cellules reconstruites avec la masse terrestre; ce diagnostic est déduit de l’ordre des opérations et des journaux, pas d’un profilage instrumenté.

Corrections préparées pour la reprise :

- En cas de repli global de la polygonisation, réutiliser aussi les géométries de cellules B, afin d’éviter de fabriquer un autre graphe en re-clippant les mêmes cellules.
- Comparer les adjacences par intersection linéaire exacte, sans buffer; le critère de longueur positive existant reste celui du graphe candidat. Aucun seuil universel de franchissement n’est ajouté.
- Remplacer l’overlay mondial bloquant par des différences d’aires calculées par territoire. Les valeurs sont explicitement documentées comme sommes par territoire, sans déduplication globale des résidus inter-territoires.
- Marquer la mesure côtière « inchangée par construction » : ces variantes portent sur les frontières terrestres et ne constituent pas une qualification indépendante de la simplification des côtes.
- Porter le délai de l’étape de simplification à 150 minutes et celui du job à 180 minutes, pour permettre l’exécution des quatre variantes dans un même run.

La qualification finale des 22 contacts courts reste ouverte. Le fichier d’audit précédent conserve des mesures sur 384 relations historiques absentes du graphe exact, mais la liste source qui identifie spécifiquement les 22 n’est pas persistée dans les documents examinés. Ne pas en déduire un seuil de gameplay ni attribuer arbitrairement 22 paires. Les 29 relations déjà qualifiées de non terrestres restent exclues.


## Phase 2.1 — résultats du run mondial 52518547730

Le run GitHub Actions [52518547730](https://github.com/Keryas777/world-conquest/actions/runs/52518547730) a exécuté les quatre reconstructions mondiales en 50 min 31 s pour l’étape principale. Les tests Playwright WebKit ont réussi en portrait (320×568, 375×667, 390×844, 430×932) et paysage (844×390). L’artefact complet est [18148391424](https://github.com/Keryas777/world-conquest/actions/runs/52518547730/artifacts/18148391424), SHA-256 `90c076283aeca32514ad22f03ffad583e4be22431a9b47d3bd1656f6a28b714b`; le paquet viewer préparé est [18148830666](https://github.com/Keryas777/world-conquest/actions/runs/52518547730/artifacts/18148830666), SHA-256 `26f60fee4034848fc548655c33d83eb0fa5307dbdd2b1919e729ba0479a91821`.

Les quatre variantes ont échoué au contrôle de reconstruction territoriale et ont basculé entièrement vers les géométries B. Les premières polygonisations ont attribué 186/243 territoires pour Adaptatif, 185/243 pour Référence 40, 184/243 pour Référence 85 et 184/243 pour Angles protégés. La reprise locale a obtenu 187/243 pour chacune; les 56 territoires restants ont déclenché le repli global. Le résultat final affiche néanmoins 9 895 cellules valides et 26 177 adjacences, parce que les cellules sources B ont aussi été conservées. Ces comptes ne valident donc pas les variantes simplifiées et ne démontrent pas la conservation de leur graphe après simplification.

Aucune variante n’est qualifiée; aucune n’est recommandée pour la production. Le viewer n’a pas été publié. L’étape de lecture réutilisée qui suit extrait des artefacts existants les codes des territoires manquants, les différences d’adjacence et les mesures de provenance, sans relancer la géométrie mondiale.


## Phase 2.1 — détail des rattachements, du graphe et des échecs de reconstruction

L’extraction du rapport sur l’artefact [18148391424](https://github.com/Keryas777/world-conquest/actions/runs/52518547730/artifacts/18148391424) confirme les valeurs suivantes : reconstruction B à 9 895 cellules, 243 territoires, 26 177 arêtes de cellules, 322 couples de territoires bord à bord, 3 843 composantes terrestres et 1 577 trous. Les masques de territoire ont 271 paires qui se recouvrent, pour une somme pairwise de 2,2143 km². La qualification des variantes doit distinguer ces recouvrements source des anomalies ajoutées par une méthode; le repli actuel empêche encore cette comparaison.

| Ville | Cellule stable | Rattachement avant → après | Propriétaire avant → après | Population | Coordonnées sources | Géométrie conservée |
|---|---:|---|---|---:|---|---|
| Kafia Kingi | 373130 | SS → SD | SS → SS | 16 000 | 9,27345° N; 24,41701° E | Oui |
| Dzhankoy | 709334 | UA → XC | UA → UA | 41 731 | 45,71310° N; 34,39273° E | Oui |
| Abū Músá | 400747 | IR → IR | AE → AE | 4 213 | 25,86698° N; 55,02363° E | Oui |

Le candidat conserve les trois identifiants, coordonnées, géométries et populations. Les comptes effectifs changent seulement de SD 77→78, SS 23→22, UA 75→74 et XC 5→6. Abū Músá ne change pas de compte territorial, car B le rattachait déjà à IR. La formule des quotas n’a pas changé, aucune ville n’a été resélectionnée et les quotas théoriques n’ont pas été recalculés faute de tables de quotas dans cette expérience.

La qualification persistée dans le candidat couvre 384 arêtes historiques absentes du graphe exact, avec mesures métriques et sans longueur minimale universelle : 54 contacts ponctuels, 206 intersections surfaciques sans frontière linéaire, 34 cas classés séparés par l’eau avec un plus proche intervalle, 90 cas disjoints à distance mesurée. Les 54 contacts ponctuels et les 90 cas disjoints sont marqués pour revue dans ce fichier; leurs couples de cellules et territoires, types d’intersection, longueurs historiques, distances et composantes sont dans `global-frontier-phase21-contact-qualification.json`. Le candidat exact reste à 26 177 arêtes; aucun de ces cas n’a été ajouté automatiquement.

Le rapport de phase 1.5 indiquait 22 contacts ponctuels ou très courts parmi 92 relations, mais ne conservait pas leurs identifiants dans le journal accessible. L’artefact courant décrit 384 différences entre le graphe historique et B et ne porte pas de marqueur reliant une partie précise à ces 22. Je ne les assimile donc pas aux 54 contacts ponctuels ni aux 22 couples territoriaux présents dans une autre classe de mesures. Leur décision individuelle reste ouverte jusqu’à récupération de la liste de référence. Les 29 relations historiques déjà qualifiées de non terrestres restent exclues.

| Méthode | Territoires attribués, premier essai → reprise locale | Repli global | Cellules identiques à B | Sommets | Fichier |
|---|---:|---:|---:|---:|---:|
| Adaptatif | 186 → 187 / 243 | Oui | 9 895 / 9 895 | 592 067 | 18 882 729 octets |
| Référence 40 | 185 → 187 / 243 | Oui | 9 895 / 9 895 | 592 067 | 18 882 759 octets |
| Référence 85 | 184 → 187 / 243 | Oui | 9 895 / 9 895 | 592 067 | 18 882 767 octets |
| Angles protégés | 184 → 187 / 243 | Oui | 9 895 / 9 895 | 592 067 | 18 882 809 octets |

Les quatre sorties ont le même SHA-256 géométrique `cb30b4e05b7d6758bb883eead0e6a524fb3ad7d974f265c62ac749431ee91472`, 0 cellule gagnée ou perdue par simplification, et 0 % de réduction effective des sommets. Chaque reprise locale laisse les mêmes 56 territoires sans face reconstruite : `AD AF AL AT BE BG BI BN BO BT BW CF CG CH CM CZ DJ DZ EH GE GF GM GN GT HU IL IQ KG LA LB LI LS LU LV MA MD ME MK ML NE NP PL PY RO RS RW SI SK SN SY SZ TD TG UG UY XK`. Cette liste identique après restauration des contours montre que le blocage n’est pas propre au paramètre de l’une des quatre méthodes. Elle ne permet pas de choisir une variante.

Le bilan de position des germes indique 371 cellules dont le germe est hors de son masque territorial et 2 germes à l’intérieur du territoire mais hors de leur cellule source. C’est une mesure de référence, pas encore une comparaison A/B/C. Aucun germe n’a été déplacé. La question D-04 reste ouverte.

Le commit `5f4e31f9b462658deb42e802070a725209df0330` a exécuté le rapport réutilisé [52533013375](https://github.com/Keryas777/world-conquest/actions/runs/52533013375) avec succès : Build réussi; reconstruction mondiale, Playwright et upload ignorés. Il a servi uniquement à extraire les résultats ci-dessus.

Une qualification ciblée du réseau source est lancée sur les échantillons déjà définis (Europe occidentale, Balkans/Europe centrale, Afrique centrale et orientale, Amérique du Sud, puis France, Allemagne, Pays-Bas, Tchad et Rwanda isolés). Elle compare le réseau partagé/côte actuel à la noding et polygonisation des contours sources complets, avec diagnostic d’intersections et de surfaces. Elle doit préciser si les 56 absences proviennent de contours manquants, de recouvrements, d’îles ou de l’attribution des faces. Ce travail est ciblé sur la réparation du protocole et ne qualifie pas encore de méthode simplifiée.


### Phase 2.1 — qualification du réseau source sur échantillons, 29 décembre 2026

Le run GitHub Actions #52535495487 (commit `d60d1f8496629615f247b9b3d1eb510bef49d976`) a terminé avec succès l’audit ciblé du réseau source. Ce premier essai chargeait `docs/voronoi-graph.json`, c’est-à-dire le graphe historique du dépôt, et non Reconstruction B; ses résultats servent uniquement à isoler le défaut de polygonisation et ne qualifient pas B.

Sur l’Europe occidentale, les Balkans/Europe centrale, l’Afrique centrale/orientale et l’Amérique du Sud, le réseau partagé actuel reconstruit respectivement 5/9, 3/14, 7/13 et 4/6 territoires. Il laisse 4, 11, 6 et 2 territoires manquants et change respectivement 13, 28, 24 et 9 adjacences. Les nombres de dangles sont 114, 196, 227 et 176. Une déduplication explicite ou `UnaryUnion` du même réseau ne résout pas ces échecs.

La variante construite depuis les contours territoriaux complets et noded/dissous par `UnaryUnion` reconstruit 9/9, 14/14, 13/13 et 6/6 territoires; zéro territoire invalide ou manquant, zéro dangle, zéro cut edge et zéro adjacence modifiée dans ces quatre échantillons. Les cas isolés France, Allemagne, Pays-Bas, Tchad et Rwanda se reconstruisent déjà sans écart avec les deux réseaux.

Le contrôle mondial de ce run historique a recensé 296 paires de masques territoriaux qui se recouvrent; l’union des cellules source n’a pas abouti. Ces chiffres appartiennent au graphe historique, pas à B. Prochaine vérification : réexécuter le même échantillonnage sur l’artefact qualifié de Reconstruction B avant tout changement mondial de la construction des surfaces. L’artefact des résultats est le `global-frontier-preview` du run #52535495487 (ID 18151264554; SHA-256 `a5af7b6e830d84f6bf45c8970c212c6795b6310d1f056b9c2d1e8e3847cdef63`).


### Résultat du run 52539958363 et correction du routage, 29 décembre 2026

Le run [52539958363](https://github.com/Keryas777/world-conquest/actions/runs/52539958363) a terminé avec succès, mais il n’a pas utilisé Reconstruction B. Le détecteur de périmètre a laissé `source_network_targeted_only=false`; le téléchargement de l’artefact B a été ignoré et l’étape lancée était l’audit mondial du graphe historique `docs/voronoi-graph.json`. Ce run ne qualifie donc pas le graphe candidat B.

L’audit du réseau partagé historique a reconstruit 183/243 territoires, avec 60 manquants; la polygonisation a relevé 3 134 dangles et 881 cut edges. La comparaison par contours territoriaux complets a reconstruit 243/243 territoires, sans territoire invalide ou manquant, dangle, cut edge ou anneau invalide. Cette différence est un indice concret pour corriger le protocole de reconstruction, mais elle provient du graphe historique et ne valide pas encore cette méthode sur B. Les 296 paires de masques qui se chevauchent et l’échec de l’union des cellules de ce run appartiennent également à ce graphe historique.

L’artefact de diagnostic est [18154365286](https://github.com/Keryas777/world-conquest/actions/runs/52539958363/artifacts/18154365286). Aucun viewer n’a été déployé à partir de ce run.

La version de workflow qui a introduit le correctif suivant contenait six copies de blocs d’étapes. Le commit `e4d8265f8c4f890165aa569717d7bb2ae1e5ebe7` restaure la définition unique depuis la version antérieure intacte, puis ajoute deux voies ciblées : la détection des changements liés à `Program.cs` et une option manuelle `phase21_source_network_targeted`. Cette option doit télécharger l’artefact `global-frontier-phase21-complete` du même branch, exécuter l’audit ciblé et déposer un artefact de rapport de sept jours. Elle ne modifie pas le déploiement Cloudflare.

L’outil GitHub disponible dans cette session ne permet pas de lancer `workflow_dispatch`; aucun run `pull_request` n’est apparu après les commits API. Le prochain résultat qualifiant exige donc un lancement manuel depuis Actions, sur `work/world-frontier-finalization`, avec `phase21_source_network_targeted` cochée. La branche et la PR #71 restent ouvertes, en brouillon et non fusionnées.

### Complément de provenance — six villes éloignées, 29 décembre 2026

- **La Aguada (VE)** — GeoNames 3785489 confirme le point source 11.27667° N, 67.46444° O, la population 7 261 et le rattachement général à Falcón. Le point est à 80,454 km du masque candidat selon l’inventaire existant. GeoNames possède aussi une autre fiche « La Aguada » (3766146) à 11.27263° N, 69.46830° O dans la municipalité de Colina. Il s’agit d’identifiants distincts; la seconde fiche ne justifie pas un déplacement automatique de la première. La position et la chaîne qui a sélectionné 3785489 restent à examiner.
- **Nukunonu (TK)** — LINZ dispose d’un jeu vectoriel de 3 polygones résidentiels, dont « Nukunonu Village », et d’un jeu de 62 polygones de sable, EPSG:32702, sous CC BY 4.0. Ce sont des sources concrètes pour reconstruire les îlots habités et le masque, plutôt que de déplacer la ville. Le jeu résidentiel doit être contrôlé avec les polygones d’îlots, car il ne représente pas seul l’ensemble des atolls.
- **Kōzushima (JP)** — la JMA décrit une île d’environ 6 km nord-sud sur 4 km est-ouest; la GSI propose des cartes topographiques de Kouzu Island. Une source de contour insulaire est donc identifiée, mais l’import ou la numérisation de sa géométrie n’a pas été réalisé.
- **Maniitsoq (GL)** — Asiaq est l’autorité cartographique du Groenland et publie gratuitement des cartes de base techniques pour les villes et établissements; sa documentation illustre aussi une carte au 1:100 000 de Maniitsoq. Cette source peut servir à contrôler la côte et la position urbaine. Aucune géométrie n’a été incorporée au candidat.
- **Sapa (PH)** — GeoNames 1687343 confirme 5.15440° N, 120.32410° E, la population 2 572 et la hiérarchie Tawi-Tawi. Cette confirmation correspond à l’identifiant retenu; le point est à 10,009 km du masque candidat selon l’inventaire existant. Le contrôle de terrain/masque reste à faire.
- **Neft Daşları (AZ)** — le ministère azéri de l’Énergie décrit une plateforme urbaine offshore bâtie sur des pieux métalliques, à 42 km au sud-est de la péninsule d’Absheron. Il s’agit d’une installation humaine réelle en mer, pas d’une île naturelle à rétablir. Son intérêt comme ville jouable et la manière de la relier aux règles terre/mer restent des décisions de jeu; le point est à 19,297 km des masques candidats selon l’inventaire existant.

Sources de provenance consultées : [GeoNames La Aguada 3785489](https://www.geonames.org/3785489/la-aguada.html), [GeoNames Sapa 1687343](https://www.geonames.org/1687343/sapa.html), [LINZ — résidentiel Tokelau](https://data.linz.govt.nz/layer/52156-tokelau-residential-area-polygons-topo-125k/), [LINZ — sable Tokelau](https://data.linz.govt.nz/layer/52159-tokelau-sand-polygons-topo-125k/), [JMA — Kōzushima](https://www.data.jma.go.jp/vois/data/filing/souran_eng/volcanoes/061_kozushima.pdf), [GSI — cartes topographiques de Kouzu Island](https://www.gsi.go.jp/ENGLISH/page_e30241.html), [Asiaq — cartes et information géographique](https://www.asiaq.gl/mapping-geographic-information/), [ministère de l’Énergie d’Azerbaïdjan — Oil Rocks](https://minenergy.gov.az/en/maariflendirici-melumat/dunyada-ilk-defe-acic-denizde-salinan-neft-platformasi).

Aucun essai A/B/C de position de ville, import de géométrie insulaire, qualification individuelle des 22 contacts courts ou reconstruction simplifiée sur B n’est achevé à la date de cette note. La recherche ci-dessus établit des pistes de source; elle ne modifie pas les coordonnées, les masques, le graphe candidat ni D-04.
