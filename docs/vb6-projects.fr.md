# Projets VB6
<sup>_This document is available in [English](vb6-projects.html)_</sup>

RDCore travaille sur un _espace de travail_ : un dossier muni d'un fichier de projet, `.rdproj`, qui nomme les modules, les autres fichiers et les
références du projet. Un projet VBA en obtient un avec `rdc new` (voir [Apporter un projet VBA](getting-started.fr.md#apporter-un-projet-vba)). Un
projet Visual Basic 6 l'obtient de son `.vbp`.

---
## Importer un `.vbp`

```
rdc import <chemin>
```

`<chemin>` est le `.vbp`, ou un dossier qui en contient un. Le `.rdproj` est écrit à côté du `.vbp`, qui reste tel quel. Le `.rdproj` garde la trace du
`.vbp` dont il est issu (`SourceProject`), ce qui fait de l'espace de travail un espace VB6 pour un éditeur qui ne précise pas le langage lui-même. `rdc run`, `rdc bench` et `rdc build` en tirent aussi le langage, quel que soit le paramètre, et un programme que `rdc build` produit s'exécute en VB6.

|Du `.vbp`|Dans le `.rdproj`|
|---|---|
|Le nom du projet|Le nom du projet.|
|Les modules, les classes et les formulaires|Des modules.|
|Les contrôles utilisateur, les pages de propriétés, les documents utilisateur, les concepteurs, les documents liés, le fichier de ressources|Des fichiers du projet, qui ne sont pas compilés.|
|Les références|Des références aux bibliothèques dont la plateforme a une description, par GUID et par version.|
|Les arguments de compilation conditionnelle (`CondComp`)|Les constantes de précompilation du projet.|

Ce qui ne peut pas être repris est omis, et l'importation dit quoi et pourquoi :

- une référence à une bibliothèque dont la plateforme n'a pas de description (`rdc export-library` peut en décrire une; voir [Le _shell_ et les commandes rdc](rdc.fr.md#les-commandes));
- une référence à un autre projet;
- un contrôle ActiveX : la plateforme n'en héberge aucun;
- un fichier à un chemin absolu sur un autre lecteur que le dossier du projet;
- un objet de démarrage autre que `Sub Main`, comme un formulaire, et le type du projet;
- une ligne `CondComp` que VB6 lui-même refuse.

Les règles complètes sont dans [**RD-VBAL §2.2.3.5** Importing a VB6 Project](specs/rd-vbal.2.2.3.projectfile.md#2235-importing-a-vb6-project).

### Importer de nouveau

Après une modification du projet dans l'IDE de VB6, importez de nouveau le `.vbp` : `rdc import --force <chemin>`. Le `.vbp` remplace ce que le
`.rdproj` dit du nom, des références, des fichiers et des arguments de compilation conditionnelle. Le `.rdproj` garde le reste, comme ses fichiers de
paramètres. Sans `--force`, `rdc import` garde un `.rdproj` existant.

### De mauvaises lettres : un projet dans une autre page de codes

Un projet écrit sur un ordinateur russe, polonais ou japonais peut afficher de mauvaises lettres, dans ses formulaires et dans son code, sans aucun message.
Un fichier enregistré par VB6 contient son texte dans la page de codes ANSI de l'ordinateur qui l'a écrit. RDCore ne la détecte pas : il prend la page de
codes du paramètre `Environment.AnsiCodePage`, qui vaut 1252 (Europe de l'Ouest) tant que vous n'en choisissez pas une autre. Choisissez celle de
l'ordinateur du projet :

```
rdc config Environment.AnsiCodePage 1251
```

Dans le _shell_, la commande est `CONFIG Environment.AnsiCodePage 1251`. Les pages de codes les plus courantes sont 1250 (Europe centrale),
1251 (cyrillique), 932 (japonais) et 936 (chinois simplifié).

Le paramètre vaut pour les fichiers de module qui n'ont pas de marque d'ordre des octets et ne sont pas en UTF-8 valide, et pour les textes qu'un
formulaire VB6 garde dans son `.frx`, comme un long texte, les éléments d'une liste et une infobulle. Il prend effet au prochain démarrage de la
plateforme. Un programme produit par `rdc build` garde la page de codes avec laquelle il a été construit : reconstruisez-le.

---
## Le langage

La plateforme sert un espace de travail en VBA, à moins que son client nomme un autre langage. Un client nomme VB6 `vb6`
([**RD-VBAL §2.0.2.1.1** The language](specs/rd-vbal.2.0.2.client-server-capabilities.md#20211-the-language)).

Servi en VB6, un projet a deux bibliothèques qu'il ne liste pas parmi ses références, comme dans l'IDE de VB6 :

- `VBRUN` : les constantes de tout projet VB6 (`vbTwips`, `vbHourglass`, `vbChecked`, `vbLeftButton`) et la classe `PropertyBag`;
- `VB` : `Form`, ses contrôles, et les objets `App`, `Screen`, `Printer`, `Clipboard` et `Forms`.

Les contrôles d'un formulaire sont des noms de son module. Un contrôle d'un groupe de contrôles est nommé avec son indice : `Command1(0)`.

Un groupe de contrôles, d'éléments de menu ou d'autres contrôles, a `Count`, `LBound` et `UBound`, et `For Each` parcourt ses éléments dans l'ordre de
leurs indices. Ses éléments partagent un gestionnaire de chaque événement, qui reçoit d'abord l'indice de l'élément :
`Private Sub mnuRecent_Click(Index As Integer)`. L'`Index` d'un élément est son indice dans le groupe; un contrôle qui n'est dans aucun groupe lève 343.

`Load picCell(3)` ajoute l'élément d'indice 3, et `Unload picCell(3)` retire un élément que le programme a chargé. Un contrôle chargé est une copie masquée
de l'élément de plus petit indice; un élément de menu chargé se place parmi les autres dans l'ordre de leurs indices. Ils lèvent ce que VB6 lève : 360
pour un élément déjà chargé, 341 pour un indice négatif, 6 pour un indice supérieur à 32767, 340 pour un indice qu'aucun élément n'a, 362 pour un élément du
fichier du formulaire, et 361 pour un élément de menu qui n'est dans aucun groupe.

On atteint les éléments d'une ListBox et d'une ComboBox comme dans VB6, sur une liste du fichier du formulaire comme sur une liste que `Controls.Add`
ajoute : `AddItem`, `RemoveItem`, `Clear`, `List(Index)`, `ItemData(Index)`, `ListIndex`, `ListCount`, `NewIndex` et `Text`, et `Selected(Index)` et
`SelCount` pour une ListBox. Ils lèvent ce que VB6 lève : 5 pour un indice d'`AddItem` hors de 0 à `ListCount` et un indice de `RemoveItem` hors des
éléments, 381 pour un indice d'`ItemData` ou de `Selected` hors des éléments, 380 pour un `ListIndex` hors de -1 à `ListCount` - 1, et 383 pour une
affectation à `ListCount`, `NewIndex` ou `SelCount`. `Column` est un membre de la ListBox de MSForms, et lève 438.
**Ajout de RD-VBA :** `ItemIcon(Index)` est l'image dessinée devant un élément, une `StdPicture` qu'on lit et affecte (par `Let` ou `Set`) comme un
`Picture`. Une image que `LoadPicture` a donnée au programme se relit comme le même objet et suit son élément dans `AddItem` et `RemoveItem`; un élément
qui n'en a pas lit `Nothing`. Un indice hors des éléments lève 381.

La `Font` d'un contrôle est un `StdFont`, le même objet à chaque lecture. Une modification faite par elle change chaque contrôle qui la détient, et
`Set Text2.Font = Text1.Font` partage la police. Un `Set` d'une police du programme la partage aussi : après `Set Label1.Font = f`,
`Label1.Font Is f` est True, une modification faite par l'une se voit par l'autre, et un contrôle à qui l'on donne une autre police cesse de suivre `f`.
`Text1.Font = "Arial"` en affecte le `Name`, son membre par défaut, et un `Set` à `Nothing` lève 380. `FontBold`, `FontItalic`, `FontName`,
`FontSize`, `FontStrikethru` et `FontUnderline` sont le `Bold`, l'`Italic`, le `Name`, le `Size`, le `Strikethrough` et l'`Underline` de la `Font`.

Une image définie dans le concepteur de la feuille est une `StdPicture`, le même objet à chaque lecture : `Set Image1.Picture = Image2.Picture` la donne
à un autre contrôle, `SavePicture` l'écrit, et elle reste utilisable après que son contrôle a reçu une autre image ou que sa feuille est déchargée. Une
propriété d'image qui n'en a pas, comme une `Picture` ou un `MouseIcon`, lit une image vide, dont le `Type` et le `Handle` valent 0, et jamais `Nothing`,
comme en VB6. `PaintPicture` lève 481 pour une image vide.

> [!NOTE]
> **Non implémenté.** L'icône par défaut de VB6 : l'`Icon` d'une feuille dont le concepteur n'en définit aucune lit une image vide.

Un objet affecté à une propriété texte, numérique ou booléenne d'un contrôle donne la valeur de son membre par défaut, en liaison tardive comme en
liaison anticipée : quand `o` est un contrôle déclaré `As Object`, `o.Tag = Text2` conserve le texte de `Text2`. En liaison tardive, `Nothing` et un
objet sans membre par défaut lèvent 13, et la propriété garde sa valeur.

Une feuille et un PictureBox dessinent avec `Cls`, `Line`, `Circle`, `PSet`, `Point`, `PaintPicture`, `Scale`, `CurrentX` et `CurrentY`, dans leur
propre échelle. `PaintPicture` dessine une image du programme, comme celle que donne `LoadPicture`, ou la `Picture` d'un autre contrôle. Il lève ce que
VB6 lève : 91 pour `Nothing` et, en liaison tardive, 13 pour une valeur qui n'est pas un objet et 481 pour un objet qui n'est pas une image.

Les `Left`, `Top`, `Width` et `Height` d'une feuille sont ceux de sa fenêtre entière, en twips, avec sa barre de titre, ses bordures et sa barre
de menus, et en affecter un déplace ou redimensionne la fenêtre; `ScaleWidth` et `ScaleHeight` sont l'intérieur. Une feuille dont le
`StartUpPosition` est Manual s'ouvre où son fichier le dit. Sous Linux, le gestionnaire de fenêtres a le dernier mot sur la place d'une fenêtre.

Le `WindowState` d'une feuille se lit et s'affecte avec `vbNormal`, `vbMinimized` et `vbMaximized`, et déplacer ou redimensionner une feuille réduite
ou agrandie lève 384, comme dans VB6.

Le `Container` d'un contrôle est la feuille, le Frame ou le PictureBox qui le détient. `Set Command1.Container = Frame1` déplace le contrôle, avec ce qu'il
détient, dans un autre conteneur de la même feuille. Il garde sa place en pixels, et son `Left` et son `Top` se lisent dans l'échelle du nouveau conteneur.
`Nothing`, un contrôle qui n'en détient pas d'autres (un TextBox), le contrôle lui-même, un contrôle qu'il détient, et une autre feuille ou ses
contrôles lèvent 425. Un Timer n'a pas de `Container` (438), et une affectation sans `Set` lève 438.

### L'unité de `Screen`

`Screen.Width` et `Screen.Height` sont en twips dans un projet VB6, et `Screen.TwipsPerPixelX` vaut 15. Ils sont en pixels dans un projet RD-VBA, où
`TwipsPerPixelX` vaut 1.

Un projet VB6 dont des feuilles sont portées vers RDForms peut les avoir en pixels aussi, comme le sont les `Left` et `Width` de ces feuilles. Pour le
choisir, portez le projet avec `rdc port --unit pixels` ([Porter un formulaire vers RDForms](rdc.fr.md#porter-un-formulaire-vers-rdforms)), qui écrit ceci dans
le `ProjectInfo` du `.rdproj` :

```json
"ScreenUnit": "Pixels"
```

Sans cela, ou avec `"Twips"`, le projet reste en twips. Un programme de plusieurs projets a l'unité du projet que vous exécutez.

Avec ce choix, `Screen` est en pixels pour tout le projet, et une feuille VB6 qui n'est pas portée reste en twips : `(Screen.Width - Me.Width) / 2` est alors faux dans cette
feuille. Le portage donne un avertissement pour chaque ligne semblable.

Changer `ScreenUnit` à la main dans un projet dont les feuilles sont portées ne change aucun code. Pour passer des twips aux pixels, réécrivez les lignes qui
lisent `Screen` :

|Code|Réécrit|
|---|---|
|`Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30`|`Me.Left = (Screen.Width - Me.Width) / 2`|
|`VB.Screen.Width` ou `VB.Screen.Height`, dans toute autre ligne|`(VB.Screen.Width / VB.Screen.TwipsPerPixelX * 15)`, en twips dans les deux unités|
|`VB.Screen.TwipsPerPixelX` que le code lit avant ces changements|`15`|

Un projet RD-VBA dont le code lit `VB.Screen` en twips demande les mêmes changements.

> [!NOTE]
> **Non implémenté.**
> - Une feuille ou un PictureBox qui n'est pas affiché ne dessine rien, et son `Point` donne -1, quel que soit son `AutoRedraw`. VB6 dessine sur
>   celui dont l'`AutoRedraw` est True.
---
## Exécuter un projet VB6

L'importation fait de `Startup="Sub Main"` le point d'entrée du projet (`"entryPoint": "Main"`), à moins que le `.rdproj` en nomme déjà un. Un autre
objet de démarrage, comme un formulaire, n'est pas repris. `rdc run` et `rdc build` démarrent le programme au `Sub Main` du seul module standard qui en
déclare un, ou à la procédure que le `.rdproj` nomme dans sa section `build` :

```json
"build": { "entryPoint": "Module1.Main" }
```

Voir [Exécuter un programme](rdc.fr.md#exécuter-un-programme).

---
[ACCUEIL](index.fr.md) • [HOME](index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.html) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.html) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
