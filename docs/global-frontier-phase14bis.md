# Clôture de qualification géographique — phase 1.4 bis

Date : 2026-12-25. Cette note documente le candidat géographique de référence, en lecture seule. Elle n’actualise pas la géométrie de production et ne lance pas de recalcul.

## Références et état

- PR #71 : ouverte, en brouillon et non fusionnée.
- Branche : `work/world-frontier-finalization`.
- Artefact qualifié réutilisé : #16817694122 (SHA-256 `76e9ad1b3d035ac0b56561dd47b7387ab3cf1190922a2ed1edd71fec6bc2e221`).
- CI de la branche avant cette note : #51205318394, succès; étapes géographiques ignorées.
- Viewer privé : https://world-conquest-preview.deliriousfan7.workers.dev.
- Aucun changement Cloudflare, aucune dépense, aucune modification des données de production.

L’artefact provient du run #49413430213, head `cca49b9ebe9881de0fae1c11e81e0c19590709f9`. Les neuf commits postérieurs vers le SHA documenté par la PR concernent le viewer, son empaquetage, ses tests et sa documentation; ils ne changent pas les géométries du candidat.

## Candidat fonctionnel

- 243 territoires et 9 895 cellules; zéro cellule vide ou géométrie invalide dans le contrôle sérialisé antérieur.
- 26 177 frontières cellulaires linéaires positives, formant un graphe terrestre non orienté symétrique.
- 322 couples de territoires avec frontière de cellules.
- 215 composantes terrestres, dont 143 cellules isolées par voie terrestre; la plus grande composante compte 6 633 cellules.
- Aucune nouvelle arête par rapport au graphe historique.

Les 292 contacts tolérés sans ligne exacte (206 MultiPoint, 54 Point, 32 disjoints) sont exclus du candidat et n’affectent pas ses composantes. Les 92 liens cellulaires historiques absents et les 19 écarts territoriaux restent documentés comme cas de qualification, sans restauration artificielle. Les connexions maritimes futures restent distinctes du graphe terrestre.

## Résidus numériques

Le candidat présente 1 570 trous supplémentaires (152,79 m² cumulés; maximum 1,2495 m²) et 2 360 micro-chevauchements interterritoriaux (156,19 m²; maximum 0,8993 m²). Ils sont acceptés provisoirement pour l’inspection cartographique et le prototypage; aucune correction mondiale n’est justifiée uniquement pour annuler les compteurs. Cela ne prouve pas l’absence d’ambiguïté d’une sélection spatiale à très fort zoom. Le futur moteur devra s’appuyer sur l’identifiant stable de cellule et un départage déterministe.

## Villes hors masque

373 coordonnées sources sont hors de leur masque attendu; 67 sont dans un autre masque et 8 sont à plus de 10 km, dont 2 dans les deux catégories (73 cas prioritaires distincts). Préserver coordonnées, `territoryCode`, `ownerCode`, identifiant de cellule et quotas. Une coordonnée d’affichage ou de jeu à l’intérieur de la cellule devra rester une valeur dérivée distincte. Les arbitrages territoriaux authentiques restent humains; les résidus de littoral et de résolution suivent une politique systémique.

## Statut de la phase suivante

Le candidat est utilisable en lecture seule pour les prototypes et les tests du réseau terrestre. Il ne devient pas une référence de production figée avant les arbitrages territoriaux prioritaires et la définition d’un point de jeu intérieur déterministe. La simplification mondiale reste à valider séparément.

## Proposition pour la spécification vivante

Documenter la référence 9 895 cellules, le graphe terrestre candidat de 26 177 arêtes, la tolérance des résidus mesurés pour le prototypage, ainsi que la séparation entre coordonnées sources, cellule, point d’affichage, territoire et propriétaire politique. Cette note ne modifie pas la spécification vivante ni ses statuts de décision.
