# Modifier et continuer
<sup>_This document is available in [English](edit-and-continue.html)_</sup>

---
## De quoi il s'agit

Votre programme est interrompu : à un point d'arrêt, à une instruction `Stop`, ou après un pas à pas. Vous lisez ses variables, vous voyez ce qui ne va pas,
et vous modifiez le code sur-le-champ. Puis vous poursuivez : `CONT` dans le REPL, **Continuer** ou un pas dans le débogueur. Le programme reprend là où il
était, avec votre code modifié, sans recommencer.

L'éditeur VBA d'Office en fait une partie. Mais bien des modifications l'amènent à réinitialiser le projet (« Cette action réinitialisera votre projet,
continuer quand même? »), et tout ce que le programme avait accumulé jusque-là est perdu. RD-VBA applique toutes les modifications qu'il peut appliquer
correctement, soit plus que l'éditeur VBA. Quand une modification ne peut pas être appliquée, RD-VBA ne met pas fin à votre programme : il continue
d'attendre là où il est, vous dit quelle modification fait obstacle et pourquoi, et vous laisse choisir. Vous pouvez annuler la modification et poursuivre,
ou relancer le programme.

## Ce qui s'applique quand vous poursuivez

**Le code qui ne s'exécute pas en ce moment :**
- Le corps d'une procédure où le programme ne se trouve pas. Son prochain appel exécute le nouveau code. C'est vrai aussi d'une méthode d'une classe, même
  quand des objets de la classe existent.

**La procédure où vous êtes interrompu, et les procédures qui l'ont appelée :**
- Modifiez n'importe quelle instruction de la procédure où vous êtes interrompu. Une ligne modifiée au-dessus de l'interruption n'est pas exécutée de
  nouveau. Une ligne modifiée, insérée ou supprimée au-dessous est exécutée telle qu'elle est maintenant, quand le programme y arrive.
- Modifiez la prochaine ligne à exécuter, celle de l'interruption (la ligne d'un point d'arrêt, ou celle qui suit un `Stop`), et elle s'exécute modifiée.
- Dans une procédure qui a appelé celle où vous êtes, modifiez les lignes qui suivent son appel. Elles s'exécutent modifiées au retour de l'appel. Sa ligne
  d'appel doit rester telle qu'elle était (voir plus bas).
- Les lignes peuvent bouger : une modification qui ajoute ou retire des lignes au-dessus de l'interruption est appliquée, et les points d'arrêt suivent les
  lignes où ils étaient.
- Ajoutez une variable locale, `Dim` ou `Static`, à la procédure où vous êtes ou à une procédure qui l'a appelée : elle commence à sa valeur par défaut, et
  les autres gardent leurs valeurs. Une `Dim` que vous retirez n'existe plus pour le code, et disparaît au retour de sa procédure. Une `Static` que vous
  retirez attend (voir plus bas).

**Les déclarations que vous ajoutez :**
- Une procédure, dans un module ou une classe.
- Une variable de module (`Public` ou `Private`), une `Const`, un `Declare`.
- Un `Type` ou un `Enum`, ou un membre ajouté à un `Enum`.
- Un champ d'une classe, même quand des objets de la classe existent : chacun d'eux le reçoit, à sa valeur par défaut.

**Les autres changements que le programme relit :**
- Une procédure, une variable, une `Const` ou un `Type` retiré, quand rien de ce que le programme exécute ne s'en sert encore.
- La valeur d'une `Const` ou d'un membre d'un `Enum`, sauf celle qui dimensionne un tableau ou une `String * N` de longueur fixe qui existe déjà,
  directement ou par une autre `Const` écrite en fonction d'elle, et sauf celle qu'une procédure où se trouve le programme a déjà lue (voir plus bas).
- Les paramètres d'une procédure où le programme ne se trouve pas, et ses appelants, qui sont vérifiés de nouveau.
- Une instruction `Declare` modifiée.
- Une ligne `Option` dans un module où le programme ne se trouve pas. `Option Base` attend quand ce module contient un tableau déclaré sans borne inférieure.

Les variables gardent leurs valeurs à travers chaque modification qui s'applique. Cela comprend les variables de module, les variables `Static` et les champs
de vos objets.

## Quand le programme s'arrête sur une erreur

- **Une erreur que rien ne gère :** corrigez la ligne où il s'est arrêté et poursuivez, et la ligne s'exécute telle que vous l'avez corrigée.
  Poursuivez sans la corriger, et la ligne s'exécute de nouveau : l'erreur revient et le programme s'y arrête encore, comme dans l'éditeur VBA.
  `Err` détient toujours l'erreur.
- **L'instruction suivante définie (Goto) sur une autre ligne :** le programme poursuit à partir de là, et l'erreur n'est pas levée. `Err` la
  détient toujours.
- **Une erreur que votre code gère** (`On Error GoTo`, avec l'arrêt sur toutes les erreurs) : **Continuer** la donne à votre gestionnaire.
  Modifier la ligne qui l'a levée attend la prochaine exécution, parce que le gestionnaire est déjà en route.

## Ce qui attend la prochaine exécution

Certaines modifications ne peuvent pas être appliquées à un programme déjà en cours, parce que le programme détient quelque chose que la modification
changerait sous lui. RD-VBA ne devine pas, et n'applique jamais la moitié d'une modification. Quand **Continuer** ou un pas rencontre l'une d'elles, il est
refusé : le programme continue d'attendre, et la modification est nommée avec sa raison. Annulez la modification et poursuivez, ou relancez le programme
pour l'avoir.

| Vous avez changé… | Pourquoi cela attend |
|---|---|
| Un `Type` dont le programme peut détenir des valeurs, un champ y ajouté ou changé | Ces valeurs sont déjà disposées, selon les champs qu'avait le `Type`. Le `Type` garde ces champs tant que le programme est en cours : annulez la modification et poursuivez, ou terminez le programme, et la modification s'applique. Les valeurs du projet sont alors réinitialisées, comme MS-VBA réinitialise le projet pour cette modification : chaque variable repart de sa valeur par défaut, et les objets disparaissent, comme après un `End`. |
| Une `Static` retirée d'une procédure | Ce que la procédure y a stocké survit à l'appel : relancez le programme pour qu'elle disparaisse. |
| Les bornes d'un tableau de taille fixe | Le tableau du programme a les bornes avec lesquelles il a été créé. Une fois le programme terminé, l'exécution suivante crée de nouveau le tableau, avec ses valeurs par défaut, et les autres variables de module gardent les leurs, alors que MS-VBA réinitialise tout le projet quand la déclaration est modifiée. Un changement des bornes d'un champ tableau d'un `Type`, ou d'une classe pendant qu'un de ses objets existe, réinitialise alors les valeurs du projet. |
| Le type d'une variable locale, ou d'une variable, pendant qu'elle détient une valeur | Il faudrait convertir la valeur sous le programme. Une variable de module ou une `Static` garde sa valeur, telle qu'elle était déclarée, tant que le programme est en cours : annulez la modification et poursuivez avec elle, ou terminez le programme, et la modification s'applique. |
| Une `Const` (ou un membre d'un `Enum`) qui dimensionne un tableau ou une `String * N`, changée de valeur, directement ou par une autre `Const` | Ce qu'elle dimensionne existe déjà, à son ancienne taille. |
| Une `Const` ou un membre d'un `Enum` que lit une procédure où se trouve le programme | Cette procédure a déjà lu l'ancienne valeur. |
| Une ligne `Option` d'un module où se trouve le programme | La procédure en cours garde le réglage avec lequel elle a commencé. |
| Les paramètres d'une procédure où se trouve le programme | Ses arguments ont déjà été passés, selon l'ancienne liste de paramètres. |
| La ligne au milieu de laquelle se trouve une procédure appelante (sa ligne d'appel) | Elle est déjà exécutée à moitié. |
| Toute modification d'une procédure appelante dont l'appel est dans une condition ou un en-tête de boucle (`If F() Then`, `For i = 1 To F()`) | Le programme est au milieu de cette ligne. Seul un appelant sur une simple ligne d'appel accepte des modifications. |
| La ligne d'ouverture ou de fermeture d'un bloc où vous vous trouvez : un `For`, un `For Each`, un `With`, un `Select Case`, un `Do` | Le compteur de la boucle, l'objet du `With` ou la valeur du `Select` ont été faits par l'ancienne ligne. |
| Un `GoSub` d'où le programme reviendra, ou le point où retourne un `Resume`, quand cette ligne même a été modifiée | Ils pointent dans le code tel qu'il était. |
| Ce qu'une classe implémente (`Implements`), ou ses `Event`, pendant que des objets de la classe existent | Ces objets sont atteints par ce que la classe implémente. |
| Un module devenu module de classe, ou un module qui cesse de l'être | Le programme garde le module tel qu'il était. Il change une fois le programme terminé. Un module de classe qui cesse de l'être réinitialise alors les valeurs du projet : chaque variable repart de sa valeur par défaut, et les objets disparaissent, comme après un `End`. |

**Du code qui ne compile pas :** une faute de frappe, une procédure renommée que quelque chose appelle encore, une variable non déclarée sous
`Option Explicit`. Il n'y a pas de programme à poursuivre tant qu'il ne compile pas de nouveau. Corrigez-le, et **Continuer** poursuit.

**Les fichiers d'un projet référencé**, dans un débogueur : le programme charge les fichiers des projets que votre projet référence quand il démarre, et pas
de nouveau. Après une modification enregistrée dans l'un d'eux, **Continuer**, un pas et la définition de l'instruction suivante sont refusés, et la sortie
du débogueur dit pourquoi. Annulez la modification et poursuivez, ou relancez le programme pour en tenir compte.

## Où vous le voyez

### Dans l'éditeur

Dès que vous faites une modification qui ne s'appliquera pas, l'éditeur affiche une information :
[**RDC20001** Edit not applied to the waiting program](diagnostics/rdc20001.md) (en anglais). Elle se trouve sur la déclaration ou la
procédure modifiée, là où elle est maintenant, ou, quand le code ne compile plus, là où il ne compile pas. Elle dit pourquoi, et disparaît quand vous annulez
la modification, ou quand le programme se termine.

### Dans le REPL

`CONT` et `STEP` disent quelles modifications font obstacle, chacune avec sa raison, et le programme continue d'attendre :

```text
> 5 Dim Total As Long
> 10 Debug.Print "avant"
> 20 Stop
> 30 Debug.Print "après"
> RUN
  avant
  INTERRUPTION À LA LIGNE 20
     5 Dim Total As Long
    10 Debug.Print "avant"
    20 Stop
    30 Debug.Print "après"

  ✅ PRÊT.
> 5 Dim Total As Integer
> CONT
  ⛔ IMPOSSIBLE DE POURSUIVRE
    Des modifications faites pendant que le programme attendait ne lui sont pas appliquées :
    Program.Main: une variable locale d'une procédure où se trouve le programme, dont le type a changé ou qui est devenue Static
  RUN pour recommencer.
  ✅ PRÊT.
```

`EDITS` liste en tout temps ce qui fait obstacle, sans essayer de poursuivre :

```text
> EDITS
  ⚠️ Des modifications faites pendant que le programme attendait ne lui sont pas appliquées :
    Program.Main: une variable locale d'une procédure où se trouve le programme, dont le type a changé ou qui est devenue Static
  RUN pour recommencer.
  ✅ PRÊT.
```

Quand rien ne fait obstacle, ou qu'aucun programme n'attend, il le dit :

```text
> EDITS
  Aucune modification n'attend : CONT poursuit avec toutes les modifications faites.
  ✅ PRÊT.
```

```text
> EDITS
  Aucun programme n'attend.
  ✅ PRÊT.
```

### Dans le débogueur de HexIDE

- **Enregistrez le fichier** pour qu'une modification soit appliquée. Le débogueur lit ce qui est enregistré quand vous poursuivez, faites un pas ou fixez la
  prochaine instruction, et une modification non enregistrée n'est pas vue.
- Quand une modification fait obstacle, **Continuer** et les pas sont refusés : le programme reste en pause, et la sortie du débogueur dit quelles
  modifications, et pourquoi.
- La liste des problèmes n'affiche pas RDC20001 pour un programme que HexIDE débogue. La sortie du débogueur le porte à sa place.

## Comparé à l'éditeur VBA

Mesuré dans Excel (64 bits) à un `Stop` dans une procédure, sur 44 sortes de modifications, et, pour la dernière ligne, à une erreur que rien ne
gère :

| Sorte de modification | Éditeur VBA | RD-VBA |
|---|---|---|
| Une procédure où vous n'êtes pas | poursuit | poursuit |
| Des instructions de la procédure où vous êtes interrompu, au-dessus, à ou au-dessous de l'interruption | poursuit | poursuit |
| Des instructions d'un appelant, hors de sa ligne d'appel | poursuit | poursuit |
| La ligne d'appel d'un appelant | **réinitialise** | attend, et nomme la modification |
| Une variable locale ajoutée (`Dim`) | poursuit | poursuit |
| Une variable locale retirée; une `Static` ajoutée | **réinitialise** | poursuit |
| Une variable locale changée de type, ou un `Dim` devenu `Static` | **réinitialise** | attend, et nomme la modification |
| Une variable de module `Private`, une `Const` ou un `Declare` ajoutés | poursuit | poursuit |
| Une variable de module `Public` ajoutée | **réinitialise** | poursuit |
| Une procédure ajoutée, dans un module ou une classe | **réinitialise** | poursuit |
| Un `Type` ou un `Enum` ajouté, ou un membre ajouté à un `Enum` | **réinitialise** | poursuit |
| Un champ ajouté ou changé dans un `Type` dont le programme peut détenir des valeurs | **réinitialise** | attend, et nomme la modification; le projet est réinitialisé une fois le programme terminé |
| La valeur d'une `Const` changée | **réinitialise** | poursuit, sauf si elle dimensionne ce que détient une variable, ou qu'une procédure en cours l'a lue (attend) |
| Les paramètres d'une procédure changés, pour une où vous n'êtes pas | **réinitialise** | poursuit |
| La même chose, pour celle où vous êtes | **réinitialise** | attend, et nomme la modification |
| Un `Declare` changé; une ligne `Option` ajoutée ou retirée | **réinitialise** | poursuit (une ligne `Option` : dans un module où le programme ne se trouve pas) |
| Le corps d'une méthode d'une classe dont des objets existent | poursuit | poursuit |
| Un champ ajouté à une classe dont des objets existent | poursuit | poursuit |
| La ligne où une erreur a arrêté le programme, corrigée | poursuit après elle, sans exécuter votre correction | s'exécute telle que vous l'avez corrigée |

Là où l'éditeur VBA réinitialise, il demande d'abord, et **Annuler** défait la modification. Là où RD-VBA attend, rien n'est perdu : une variable dont vous avez
changé le type garde sa valeur jusqu'à la fin du programme. Le programme reste où il était, et vous choisissez : annuler la modification et poursuivre, ou
relancer.

## Voir aussi

- [**RDC20001** Edit not applied to the waiting program](diagnostics/rdc20001.md) (en anglais)
- [Bâtissons](getting-started.fr.md)

---
[ACCUEIL](index.fr.md) • [HOME](./index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.html) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.html) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
