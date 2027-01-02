# Le _shell_ et les commandes rdc
<sup>_This document is available in [English](rdc.html)_</sup>

`rdc.exe`, à la racine de la plateforme à côté de `rdcore.json`, est le programme en ligne de commande de RDCore. Lancé seul, il ouvre le _shell_ RD-VBA.
Avec une commande, il exécute cette commande et se termine.

|Ligne de commande|Ce qu'elle fait|
|---|---|
|`rdc`|Ouvre le _shell_ sur un espace de travail temporaire qui lui est propre, supprimé à la sortie du _shell_.|
|`rdc --workspace <chemin>`|Ouvre le _shell_ sur un espace de travail (voir [Apporter un projet VBA](getting-started.fr.md#apporter-un-projet-vba)).|
|`rdc <commande> [<options>]`|Exécute une commande (ci-dessous), sans le _shell_.|
|`rdc --help`|Liste les options que prend `rdc` lui-même.|
|`rdc <commande> --help`|Liste les options de cette commande.|

À une commande qu'il ne connaît pas, `rdc` répond par la liste des commandes qu'il connaît.

---
## Le _shell_

Le _shell_ exécute ce que vous tapez. Une ligne sans numéro de ligne s'exécute sur-le-champ : `Debug.Print 6 * 7`. Une ligne qui commence par un numéro
de ligne est écrite dans le _programme courant_ : `10 Debug.Print "Bonjour"`. Le programme courant est le corps d'une procédure implicite nommée `Main`,
dans un module implicite nommé `Program`. Il reste en mémoire jusqu'à `NEW`, `LOAD` ou `EXIT`.

Une ligne numérotée dans un bloc qui n'a pas de fermeture dans le programme (un `If`, un `Select Case`, une boucle, un `With`) lance la
_complétion de bloc_. La ligne suivante s'ouvre sur
le numéro plus 10, sélectionné, et les fermetures dont le bloc a besoin s'affichent en grisé sous elle, avec leurs numéros : après `120 If x > 0 Then`,
la ligne est `130` et `140 End If` est en dessous. Tab prend le numéro, et un numéro que vous tapez le remplace. Une fois que le bloc a une
instruction, la fermeture est proposée après le numéro, et Tab la prend et valide la ligne. Chaque ligne est écrite dans le programme dès que vous la
validez. La complétion de bloc se termine à la dernière fermeture, à une ligne vide, à une commande ou à une ligne sans numéro. Elle ne renumérote
jamais une ligne : quand la ligne suivante du programme ne laisse aucun numéro pour une fermeture, le _shell_ le dit.

Sur un espace de travail (`rdc --workspace <chemin>`), le _shell_ exécute chaque ligne dans le projet de l'espace de travail : `Main`, `Program.Main` et
les autres procédures publiques du projet peuvent être appelées depuis l'invite. Il n'y a pas de programme courant. Une ligne numérotée, et les commandes qui se
servent du programme (`LIST`, `FOLD`, `NEW`, `SAVE`, `LOAD`, `RUN`, `ANALYZE`, `DUCKY`, et `CONT` vers une ligne), répondent
`ERREUR : AUCUN PROGRAMME`.

Sur un espace de travail, `BREAK` prend un module et une ligne de son fichier : `BREAK Other 9`, `BREAK Other 9 I > 5`, `BREAK TOGGLE Other 9`.
`BREAK` seul les liste sous la forme `Other 9`, et `BREAK CLEAR` les retire tous. Un module que l'espace de travail n'a pas répond
`ERREUR : MODULE NON DÉFINI`, et une ligne où ne commence aucune instruction répond `AUCUNE INSTRUCTION À Other 9`.

La langue du _shell_ est le BASIC de RDCore : la variable qu'une ligne assigne est celle que lit la ligne suivante, sans `Dim`, et `Print` seul est
une instruction.

|Commande|Ce qu'elle fait|
|---|---|
|`HELP`|Liste les commandes du _shell_.|
|`LIST`|Affiche le programme, mis en forme, ou une plage de ses lignes : `LIST 100-200`.|
|`FOLD <ligne#>`|Réduit dans un listage le bloc qui commence à une ligne (un `If`, un `Select Case`, une boucle, un `With`), ou le développe.|
|`INLAYS ON`, `INLAYS OFF`|Affiche dans un listage les indices du serveur de langage (le paramètre auquel chaque argument est donné, le type d'une déclaration qui n'en indique pas), ou les masque.|
|`NEW`|Efface le programme.|
|`SAVE [<nom>]`, `LOAD <nom>`|Écrit le programme dans un fichier texte `.rdc`, ou l'en lit. `SAVE` seul écrit dans le fichier d'où vient le programme.|
|`RUN`|Exécute le programme.|
|`ANALYZE`|Analyse le programme et rapporte ses [diagnostics](diagnostics/index.md).|
|`BREAK <ligne#> [<condition>]`|Place ou retire un point d'arrêt à une ligne; avec une condition, il attend celle-ci : `BREAK 40 I > 5`. `BREAK TOGGLE <ligne#>` le désactive ou le réactive, `BREAK` seul les liste, et `BREAK CLEAR` les retire tous.|
|`CONT [<ligne#>]`|Reprend après un arrêt, ou à partir d'une ligne : `CONT 200`.|
|`STEP`, `STEP INTO`, `STEP OUT`|Exécute une instruction du programme interrompu : sans entrer dans les appels, en y entrant, ou jusqu'à la fin de la procédure courante.|
|`STACK`|Affiche les procédures où se trouve le programme interrompu, de la plus interne à la plus externe.|
|`VARS [<n>]`, `FRAME <n>`|Affiche les variables du programme interrompu. `VARS 1`, ou `FRAME 1` puis `VARS`, porte sur la procédure appelante.|
|`EDITS`|Affiche les modifications faites lors d'un arrêt qui ne sont pas appliquées au programme, et pourquoi (voir [Modifier et continuer](edit-and-continue.fr.md)).|
|`DUCKY [<ligne#>]`|Propose ce qui peut être fait du programme, ou d'une de ses lignes, et fait ce que vous choisissez.|
|`CONFIG`|Affiche vos paramètres et les modifie, avec complétion. Les changements de mise en forme s'appliquent aussitôt.|
|`THEME LIST`, `THEME <nom>`|Liste les thèmes de couleurs du _shell_, ou en choisit un.|
|`CLEAR`|Efface la console.|
|`MEMORY`, `PEEK <adresse>`, `POKE <adresse>, <octet>`|Affiche un sommaire de la mémoire de la session, en lit un octet, ou en écrit un.|
|`EXIT`|Termine la session et quitte. `BYE` et `QUIT` font de même.|

`Ctrl+C` arrête un programme en cours d'exécution. Lors d'un arrêt (une instruction `Stop`, un `Debug.Assert` qui échoue, un point d'arrêt ou `Ctrl+C`),
le _shell_ liste les deux lignes au-dessus de la ligne de l'arrêt et les deux au-dessous, la ligne de l'arrêt étant mise en évidence, puis affiche
`INTERRUPTION À LA LIGNE` et le numéro de ligne. Une erreur d'exécution que rien ne gère arrête le programme à l'instruction qui l'a déclenchée,
comme dans le VBIDE : le _shell_ liste de la même façon les lignes autour de cette instruction, puis affiche l'erreur. `CONT` exécute de nouveau
l'instruction, et `END` termine le programme comme une instruction `End` : les variables que les lignes précédentes ont affectées, les
variables locales `Static`, les objets et les fichiers ouverts disparaissent avec lui, et aucun `Class_Terminate` ne s'exécute. Une erreur qu'une instruction `On Error` gère ne l'arrête pas. Un pas ne liste rien : il affiche
seulement `INTERRUPTION À LA LIGNE` et le numéro de ligne, ou l'erreur à laquelle il s'est arrêté. `CONFIG CLI.BreakListingLines` fixe combien de lignes
sont listées de chaque côté, à partir du prochain démarrage du _shell_; `0` n'en liste aucune. Lors d'un arrêt, vous pouvez taper des instructions comme
dans le volet _exécution_ du VBIDE, et modifier le programme avant de reprendre.

Mettre fin à un programme qui attend un appel à une procédure `Declare` ou à l'objet d'un serveur d'automatisation met fin à cet appel une demi-seconde
plus tard, s'il n'est pas terminé : quand un débogueur met fin au programme (Arrêter dans VS Code). Le programme est
arrêté sans erreur, et aucun de ses gestionnaires d'erreurs ne s'exécute. Le processus qui fait les appels est arrêté avec l'appel, et l'appel suivant en
démarre un autre. Tous les objets de ce processus sont perdus : une variable d'une autre session qui en contient un obtient l'erreur 462 à sa prochaine
utilisation. Un appel en cours d'une autre session échoue aussitôt, avec l'erreur 462, ou 49 pour une procédure `Declare`. Une
application que le programme a démarrée avec `CreateObject` et qui a son propre processus, comme Excel, reste en cours d'exécution, et peut rester ouverte
sans fenêtre.

Un appel que fait un gestionnaire d'événement est interrompu de la même façon, même quand le programme attend à un arrêt, ou attend ses formulaires une fois
son propre code terminé. Il en va de même d'un appel en cours quand un autre gestionnaire met fin au programme, avec une instruction `End` ou par une erreur
qu'il ne gère pas lui-même. Le programme est terminé quand ses gestionnaires le sont.

Un appel qui ne fait qu'attendre la fin d'un appel d'une autre session est abandonné, et le processus reste en cours d'exécution : il fait quand même
l'appel abandonné à son tour. Certains appels ne sont pas interrompus, et le programme s'arrête quand ils sont terminés :

- Un appel qui agit sur la fenêtre d'un formulaire. Un formulaire modal est masqué, ce qui met fin à son `Show`.
- Un appel à une procédure `Declare` d'une [bibliothèque approuvée](specs/rd-vbal.2.3.4.external-host.html#trusted-libraries) qui s'exécute dans le
  processus.
- Un appel qui affiche la boîte de dialogue d'un `CommonDialog`, quand le formulaire est dans le processus du programme. Seul l'utilisateur ferme la boîte de
  dialogue.
- Un appel fait par un espion, ou par une instruction tapée lors d'un arrêt.
- Un appel fait par une exécution de tests qu'on annule.

Si le programme n'est pas terminé 5 secondes après Arrêter, VS Code indique qu'il est encore en train de s'arrêter, et la session de débogage se termine quand
le programme prend fin. Sans débogueur, quand un gestionnaire a mis fin au programme et qu'un appel n'a pas pris fin 5 secondes plus tard, `rdc run` et un
programme construit l'indiquent et se terminent avec le code 1.

`Ctrl+C` dans le _shell_ est une interruption et ne met fin à aucun appel non plus.

Une ligne tapée à l'invite s'exécute sous le débogueur comme avec `RUN` : un `Stop`, un point d'arrêt ou une erreur dans le code qu'elle appelle
l'arrête là, et `STACK` montre la procédure propre à la ligne sous celle qui s'est arrêtée. Un arrêt dans un module d'un espace de travail liste les
lignes du module autour de cet arrêt comme `LIST` liste le programme, puis affiche `INTERRUPTION DANS`, le module et sa ligne. Un arrêt à une erreur
dans un module d'un espace de travail liste de la même façon les lignes du module, puis affiche l'erreur avec le module et sa ligne.

> [!NOTE]
> Le _shell_ est une façon d'essayer la plateforme. Son programme courant est une seule procédure : un projet qui en a plus s'exécute dans le _shell_
> sur un espace de travail. Le _shell_ ne prend pas en charge les numéros de ligne à la BASIC dans vos propres modules.

---
## Les commandes

Chaque commande prend un espace de travail, soit un dossier, avec ou sans `.rdproj`, soit un seul fichier de module. Un `.rdproj` ou un `.vbp` donné
comme chemin désigne son dossier, et la commande prend l'espace de travail de ce dossier. Sans chemin, elle travaille sur le dossier courant. Un dossier
sans `.rdproj` est lu comme un éditeur le lit : chaque fichier de module qu'il contient, à toute profondeur, est un module, et un seul `.vbp` qui s'y
trouve en fait un projet VB6 (voir [**RD-VBAL §2.2.3**](specs/rd-vbal.2.2.3.projectfile.md)). `rdc run`, `rdc build`, `rdc bench` et `rdc compose`
prennent le dossier d'un `.rdworkspace` qui n'a pas de `.rdproj` à lui pour le projet principal de l'espace de travail, le premier dossier que charge le
`.rdworkspace`, avec les projets que ce projet référence. Les autres projets de l'espace de travail ne sont pas chargés. Un `.rdworkspace` qui ne charge
aucun de ses dossiers est refusé, avec la raison pour chacun.

|Commande|Alias|Ce qu'elle fait|
|---|---|---|
|`rdc new <chemin>`|`n`|Fait d'un dossier un espace de travail : écrit un `.rdproj` qui nomme chaque fichier de module du dossier, et référence MSForms quand il contient un UserForm. Il crée aussi le dossier `assets`, pour les fichiers que nomment les formulaires du projet, comme les images. `--name` fixe le nom du projet (celui du dossier par défaut), `--empty` écrit un projet sans fichiers, et `--force` remplace un `.rdproj` existant.|
|`rdc import <chemin>`|`i`|Crée le `.rdproj` d'un projet VB6, à côté de son `.vbp` (voir [Projets VB6](vb6-projects.fr.md)). `--force` remplace un `.rdproj` existant.|
|`rdc port <chemin>`|`p`|Porte un formulaire VB6 ou un UserForm vers RDForms : un formulaire, ou chaque formulaire du projet dans un dossier (ci-dessous).|
|`rdc run [<options>] [<chemin>] [<arguments>]`|`r`|Exécute le programme de l'espace de travail (ci-dessous). Ce qui suit le chemin est la ligne de commande du programme, que retourne `Command$`.|
|`rdc build [<chemin>]`|`bd`|Construit un programme à partir de l'espace de travail : son exécutable et le _runtime_ sur lequel il s'exécute (ci-dessous).|
|`rdc compose [<chemin>]`|`co`|Compose l'espace de travail pour un hôte qui l'exécute sans analyseur syntaxique : écrit `bin/<configuration>/<projet>.rdcomposition`, ou le fichier que nomme `--output`, avec les descriptions des bibliothèques que son projet référence dans `Symbols` à côté. L'hôte lit les lignes actives de chaque module : les constantes du projet et les `#Const` du module choisissent les branches de chaque `#If` quand le programme est composé. La composition nomme les bibliothèques d'extensions que le projet référence, dont l'hôte donne le code (voir [RDCore.Runtime.Hosting](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.Runtime.Hosting/README.fr.md)).|
|`rdc config`|`configure`|Affiche les paramètres de la plateforme et les modifie, comme le `CONFIG` du _shell_, sans démarrer la plateforme.|
|`rdc export-library <bibliothèque>`|`xl`|Décrit une bibliothèque de types de cette machine (un fichier comme `scrrun.dll`, son identifiant ou son nom) dans un fichier qu'un projet peut référencer par son nom. `--dependencies` décrit aussi les bibliothèques dont elle dépend.|
|`rdc compilation [<chemin>]`|`cc`|Indique, pour chaque procédure, si elle s'exécute compilée, ce qui la garde dans l'interpréteur, et ce que l'interpréteur exécute pour elle lorsqu'elle est compilée.|
|`rdc bench [<chemin>]`|`b`|Chronomètre un espace de travail : son analyse syntaxique, son chargement, son analyse, puis l'exécution de chaque `Public Sub Bench*()` de ses modules standard par le moteur d'exécution configuré, avec ce que chaque cas alloue.|
|`rdc bench-msvba`|`bm`|Écrit les chiffres de référence MS-VBA des bancs d'essai (`msvba.json`, ou le fichier que nomme `--out`). Il exécute le corpus intégré, les cas d'automatisation d'Excel et les cas Declare dans MS-VBA, dans un Excel masqué, et dans RD-VBA, chacun en tours alternés qui lui sont propres sur cette machine (`--rounds`, 5; `--excel-rounds`, 3, pour les cas d'automatisation d'Excel), exécute chaque cas `--runs` fois par tour (7; `--excel-runs`, 5, pour un cas d'automatisation d'Excel), et retient l'exécution la plus rapide de chaque cas, de chaque côté. `--only corpus,excel,declare` n'exécute que les sections nommées et les réécrit dans le fichier existant. Il requiert Windows, Excel, et le paramètre « Accès approuvé au modèle d'objet du projet VBA » d'Excel; les cas Declare requièrent Excel 64 bits. Leur section est sautée, avec un avertissement, et le fichier conserve ses chiffres, lorsque la politique d'exécution ne permet pas que leur bibliothèque soit appelée dans le processus ([Appels Declare](benchmarks/declare-calls.fr.md#de-confiance-dans-le-processus); [Mesurer MS-VBA](benchmarks/index.fr.md#mesurer-ms-vba)).|
|`rdc describe-ext <extension>`|`x`|Écrit le manifeste d'une extension de la plateforme (voir [Bâtir sur RDCore](building-on-rdcore.fr.md)). `--rid` y inscrit l'identificateur d'exécution pour lequel l'extension a été publiée, comme `win-x64`. Quand la plateforme ne peut pas charger la version de RDCore.SDK de l'extension (absente, ou une autre version mineure avant la 1.0, une autre majeure à partir de la 1.0), la commande n'écrit aucun manifeste et se termine avec le code 1.|
|`rdc install`||Installe pour votre compte d'utilisateur la plateforme d'où `rdc` est lancé, et met `rdc` dans votre PATH (ci-dessous). Elle ne prend pas d'espace de travail.|
|`rdc install <package>`||Installe un paquet d'extension, le `.zip` que joint la publication d'une extension, dans la plateforme d'où `rdc` est lancé (ci-dessous).|
|`rdc uninstall <title>`||Retire une extension installée de la plateforme d'où `rdc` est lancé. L'extension que fournit la plateforme n'est pas retirée.|
|`rdc extensions`||Liste les extensions de la plateforme d'où `rdc` est lancé, chacune avec sa version et le RDCore.SDK sur lequel elle est construite, et indique si la plateforme la charge.|
|`rdc publish-ext <project> --title <Title>`||Publie le projet hôte d'une extension pour un système et l'emballe dans le paquet que prend `rdc install` (plus bas). Il faut un SDK .NET sur la machine.|
|`rdc login`||Pour la place de marché des extensions à venir : ouvre une session avec votre navigateur (plus bas).|
|`rdc logout`||Pour la place de marché des extensions à venir : ferme la session sur cette machine.|
|`rdc splash`|`s`|Écrit l'écran d'accueil de la plateforme en texte brut, que sa sortie soit une console ou non. Elle ne prend pas d'espace de travail.|

Dans une console, une commande commence par l'écran d'accueil de la plateforme. Une sortie redirigée vers un fichier ou un tube n'en a pas : elle ne contient que ce que la commande écrit.

Un verbe que déclare une extension de la plateforme (les `Verbs` de son manifeste, avec la capacité `CliCommand`) est aussi une commande de `rdc`,
listée à côté de celles-ci. `rdc <verb> <workspace> [arguments]`, ou `rdc <verb> [arguments]` dans le dossier de l'espace de travail pour un verbe dont
l'espace de travail est le dossier courant, démarre la plateforme avec cet espace de travail chargé, fait exécuter le verbe par l'extension et écrit ce
que le verbe écrit, au fur et à mesure. `rdc` arrête ensuite la plateforme et se termine avec le code de sortie du verbe. Une ligne de commande qui ne
nomme aucun dossier d'espace de travail là où le verbe en demande un, ou un dossier qui n'existe pas, est refusée avec le code de sortie 2 avant le
démarrage de la plateforme. Un verbe propre à `rdc` du même nom est celui qui s'exécute.

`rdc` s'exécute sur la plateforme de son propre dossier, qui contient `rdcore.json`. Avec n'importe quelle commande, `--platform-root <chemin>` indique la
racine d'une autre plateforme.

### Exécuter un programme

`rdc run` exécute le point d'entrée du programme :

- la procédure que le `.rdproj` nomme comme point d'entrée dans sa section `build`, `Module.Procedure` ou `Procedure` : `"build": { "entryPoint": "Module1.Main" }`. Un script se nomme par le nom de son module (`"entryPoint": "Backup"`) ou sous la forme `Module.(Script)` (`"entryPoint": "Backup.(Script)"`), qui le distingue aussi d'une procédure de ce nom, et le programme commence à ce script;
- sinon, le script du seul module standard qui est un script;
- sinon, le `Sub Main` du seul module standard qui en déclare un.

Pour un fichier de module que liste le `.rdproj` de son dossier, `rdc run` exécute ce projet à partir du module du fichier : à partir de son script, ou sinon de son `Sub Main`. Le point d'entrée que nomme la section `build` ne s'applique pas, et le reste du projet s'applique. Un fichier de module qu'aucun `.rdproj` de son dossier ne liste est un projet à lui seul.

Un projet sans point d'entrée ([RDC30001](diagnostics/rdc30001.md)), ou avec plus d'un, comme un `Sub Main` dans deux modules standard ou deux scripts ([RDC30002](diagnostics/rdc30002.md)), ne s'exécute pas. Une bibliothèque (`"build": { "outputType": "Library" }`)
ne s'exécute pas non plus, pas plus qu'un projet dont un module ne se charge pas. `Debug.Print` écrit sur la sortie standard. Dans une application console (`"build": { "outputType": "ConsoleApplication" }`), un `MsgBox` ou un `InputBox` s'affiche dans la console et on y répond, comme dans le _shell_, sous tous les systèmes d'exploitation. Dans tout autre programme, ce sont des boîtes de dialogue RDForms, affichées par-dessus ses formulaires, sous tous les systèmes d'exploitation. Sous Windows, le paramètre `CLI.NativeDialogs` les affiche plutôt comme des boîtes de dialogue Windows, dans les deux types de programmes; sous tout autre système d'exploitation, il ne change rien. Un formulaire ouvre sa propre fenêtre dans les deux cas.

|Option|Ce qu'elle fait|
|---|---|
|`-c`, `--configuration`|`Debug` (par défaut) ou `Release`.|
|`--unattended`|Personne ne répond aux boîtes de dialogue : un `MsgBox`, un `InputBox` ou la boîte de dialogue d'un `CommonDialog` fait échouer l'exécution. Le programme le sait : l'option vient en premier dans `Command$` et dans les arguments de `Main`, comme pour un programme construit, sauf si la ligne de commande du programme l'a déjà.|

Les options viennent avant le chemin. Tout ce qui suit le chemin est la ligne de commande du programme, options comprises :
`rdc run --unattended .` s'exécute sans surveillance, et `rdc run . --unattended` ne fait que donner `--unattended` au programme. Un `--` juste après le
chemin est ignoré. Sans chemin, c'est le dossier courant qui s'exécute, et `--` précède la ligne de commande du programme. Sans chemin ni
`--`, rien ne va au programme, et une option que `rdc` ne connaît pas est une erreur.

```
rdc run . --seed 42
rdc run . -- --seed 42
rdc run -- --seed 42
```

`Ctrl+C` n'arrête pas un programme qu'exécute `rdc run`.

Le code de sortie indique comment s'est passée l'exécution :

|Code de sortie|Signification|
|---|---|
|`0`|Le programme s'est terminé : son point d'entrée est revenu, il a exécuté un `End`, ou il a exécuté un `Stop` en `Release`.|
|`1`|Une erreur d'exécution l'a terminé, ou un `Stop` en `Debug` l'a interrompu, sans débogueur où s'arrêter. La sortie d'erreur indique lequel, avec le numéro et la description de l'erreur, et en dessous ce que l'erreur dit de plus, comme le formulaire qu'une exécution sans surveillance a laissé chargé.|
|`2`|Il n'a pas pu démarrer : aucun point d'entrée, un module qui ne se charge pas, ou un fichier `platform-settings.json` refusé ([**RD-VBAL §2.3.3** Configuration](specs/rd-vbal.2.3.3.configuration.md#a-platform-settings-file-that-cant-be-used)).|

### Construire un programme

`rdc build` compile l'espace de travail en un programme qui s'exécute sans l'analyseur syntaxique de RDCore, et sans les sources de l'espace de travail :
le programme s'exécute à partir de son propre dossier, où qu'il soit. Il lui faut le même point d'entrée qu'à `rdc run`.

|Option|Ce qu'elle fait|
|---|---|
|`-o`, `--output`|Le dossier où le programme est écrit; `bin/<configuration>/<runtime>/` dans l'espace de travail par défaut.|
|`-n`, `--name`|Le nom du programme; celui du projet par défaut.|
|`-c`, `--configuration`|`Debug` (par défaut) ou `Release`.|
|`-r`, `--runtime`|La plateforme pour laquelle le programme est construit, comme `win-x64` ou `linux-x64`; celle où s'exécute `rdc` par défaut.|

Le programme affiche ses boîtes de dialogue comme `rdc run`, et son code de sortie indique comment s'est passée son exécution, comme celui de `rdc run`. Exécuté avec `--unattended` parmi ses arguments, il échoue au premier `MsgBox`, `InputBox`, boîte de dialogue d'un `CommonDialog` ou formulaire qu'il affiche. L'option reste dans `Command$` et dans les arguments de `Main`.

Un programme construit appelle le monde extérieur (une procédure déclarée par `Declare`, un objet d'un serveur d'automation) comme `rdc run`, par un
second processus : son propre exécutable, relancé comme son hôte externe, qui se termine avec lui.

Un programme construit s'exécute selon la plus stricte de deux politiques d'exécution : celle que la plateforme lui donnait quand il a été construit,
et celle que donne le fichier `platform-settings.json` de son propre dossier là où il s'exécute
([**RD-VBAL §2.3.3** Configuration](specs/rd-vbal.2.3.3.configuration.md)). Aucune n'assouplit l'autre : un appel dont l'une ou l'autre met
la catégorie à `Block` déclenche l'erreur d'exécution 70, et un appel dont l'une ou l'autre la met à `Halt` arrête le programme avec `VBR50003`.
Les paramètres `AllowDllImports` et `AllowAutomation` de ce fichier, à `false`, bloquent leur catégorie de la même façon.
Sans ce fichier, le programme s'exécute selon la politique avec laquelle il a été construit. Si le fichier est refusé, le programme ne s'exécute
pas : il écrit ce qui ne va pas sur sa sortie d'erreur, et son code de sortie est 2.
Les règles que ce fichier donne pour des bibliothèques, des points d'entrée et des classes s'appliquent comme celles de la plateforme; le programme écrit
ce qui ne va pas dans l'une d'elles sur sa sortie d'erreur au démarrage
([**RD-VBAL §2.6.3** Runtime Errors](specs/rd-vbal.2.6.3.runtime-errors.md#rules-for-libraries-entry-points-and-classes)).

`rdc build` et `rdc compose` donnent le nom du projet à ce qu'ils écrivent, et refusent un projet dont le nom ne peut pas être celui d'un fichier : un nom
qui contient un caractère comme `\` ou `/`, ou que Windows réserve, comme `NUL`. Changez le nom dans le fichier de projet, nommez le programme avec
`--name` (`rdc build`), ou nommez le fichier avec `--output` (`rdc compose`). Sans `--output`, les deux refusent aussi d'écrire quand le dossier de sortie
du projet, ou quelque chose qu'il contient, mène à une autre machine.

L'exécutable est fait de l'hôte d'application .NET du _runtime_ du programme. `rdc` est livré avec les hôtes de `win-x64`, `win-arm64`, `linux-x64`,
`osx-x64` et `osx-arm64`, les _runtimes_ pour lesquels la plateforme est publiée : il construit donc un programme pour chacun d'eux, où qu'il
s'exécute. Pour un autre _runtime_, il prend l'hôte d'un SDK .NET installé. Là où ni l'un ni l'autre ne l'a, le programme est construit sans
exécutable; exécuté avec `dotnet <nom>.dll`, il n'appelle pas le monde extérieur.

L'exécutable d'un programme construit pour macOS (`osx-x64`, `osx-arm64`) est signé ad hoc, comme le SDK .NET signe celui d'une application : un Mac
doté d'une puce Apple n'exécute aucun exécutable qui n'est pas signé. La signature n'a pas de certificat : ce n'est pas une signature Developer ID.

Un formulaire RDForms au format 2026.1 peut nommer une image par le chemin d'un fichier, relatif au dossier de son projet et à l'intérieur de celui-ci
(`Icon="assets/app.ico"`). `rdc run` lit le fichier quand il crée le formulaire, et crée le formulaire sans une image qu'il ne peut pas lire. Un
programme construit transporte ces images, et `rdc build` et `rdc compose` refusent un projet dont l'une ne peut pas être lue.

Le dossier du programme contient, dans `Symbols`, une description de chaque bibliothèque que son projet référence, et de chaque bibliothèque dont elles
dépendent. Le programme les lit à partir de là, où que soit le dossier.

Quand le projet référence une bibliothèque que fournit une extension de la plateforme, le dossier contient aussi, dans `Extensions`, le dossier de
cette extension tel que la plateforme l'a : son manifeste et les fichiers que le manifeste liste. Le programme charge la bibliothèque à partir de là,
comme la plateforme, et ne charge aucune autre extension. Un programme dont le dossier ne la contient pas ne s'exécute pas, et son erreur nomme la
bibliothèque. Le construire à nouveau dans un dossier qui contenait une extension que le programme ne référence pas la retire.

Quand le projet a un formulaire Visual Basic 6.0, le dossier contient aussi RDForms, qui affiche les formulaires du programme, et les bibliothèques
natives avec lesquelles RDForms dessine, pour la plateforme du programme. Un programme sans formulaire de ce genre est construit sans eux, et le
construire à nouveau dans un dossier qui les contenait les retire.

Le dossier contient aussi les conditions de licence de ce sur quoi le programme s'exécute :

|Fichier|Conditions de|
|---|---|
|`NOTICE.md`, `LICENSE-GPLv3.md`|RDCore.|
|`LICENSE-MIT.md`|RDCore.SDK.|
|`THIRD-PARTY-NOTICES.txt`|Les autres paquets du dossier, et l'exécutable du programme.|

Transmettez-les avec le programme. `NOTICE.md` dit ce qu'elles vous demandent, et que votre propre code reste le vôtre. `rdc` les copie depuis la
plateforme d'où il s'exécute, et avertit quand il n'en a aucune à copier.

### Porter un formulaire vers RDForms

`rdc port Forms/Board.frm` porte un formulaire. Si on lui donne un dossier, `rdc port` porte chaque `.frm` du projet dans ce dossier, à toute profondeur. Le
projet est celui du dossier le plus proche, en remontant à partir de là, qui a un `.rdproj` ou un `.vbp`.

|Fichier|Après le portage|
|---|---|
|`Board.frm`|Renommé `Board.rdform`. Il garde les lignes `Attribute` et le code, réécrit là où RDForms le demande (ci-dessous), mais pas la description du formulaire qui les précède.|
|`Board.xaml`|Nouveau, à côté : le formulaire et ses contrôles, avec les images que contenait le `.frx`.|
|`Board.frx`|Supprimé si `Board.xaml` contient toutes les données que le formulaire et ses contrôles y ont, et qu'aucun autre formulaire du projet ne l'utilise. Sinon il reste, et un avertissement dit de quel contrôle il contient encore des données, ou quel formulaire l'utilise. Un `.frx` qui ne porte pas le nom du formulaire reste aussi.|
|`.rdproj`|Liste `Board.rdform` là où il listait `Board.frm`, dans chaque projet de l'espace de travail qui liste le formulaire. Un projet sans `.rdproj` en reçoit un.|

Un formulaire VB6 ou un UserForm qui contient un contrôle que RDForms ne peut pas afficher, comme un contrôle ActiveX, un contrôle `OLE` de VB6 ou un
UserControl de votre projet, n'est pas porté. Le message nomme chacun de ces contrôles avec sa classe, mais pas les contrôles qu'ils contiennent, comme
ceux des onglets d'un `SSTab`. Pour un contrôle ActiveX d'un UserForm, cette classe est son identifiant de classe.

Une propriété que RDForms n'a pas n'empêche pas le portage : elle est conservée dans le `.xaml` sous forme de texte. `rdc port` écrit un message pour chacune,
avec sa ligne dans un formulaire VB6. Il n'en écrit aucun pour une propriété qui ne change rien, comme `_ExtentX` (utilisée seulement par le concepteur de
Visual Basic), le `LinkTopic` d'un formulaire ou une propriété d'un UserForm laissée à sa valeur par défaut. Les données qu'une telle propriété a dans le
`.frx` ne sont pas dans le `.xaml` : le `.frx` reste donc.

Le portage écrit les positions et les tailles en pixels entiers, chacune arrondie séparément au pixel le plus proche, un demi vers le bas : des boutons de même
taille le restent, et aucune taille supérieure à 0 ne devient 0. Il en va de même de la zone que fait défiler un formulaire ou un Frame, de la taille des
onglets, de la largeur des colonnes, de la largeur de la liste d'une ComboBox, et des extrémités d'une Line là où elles sont en pixels. Une échelle, comme
`ScaleWidth`, et la taille d'une police en points restent telles quelles. Une longueur qui tombait entre deux pixels devient donc une autre : un bouton de
UserForm large de 85 points fait 113 pixels, ce que le code lit comme 84,75 points, et une ligne qui compare sa largeur à 85 ne les trouve pas égales. Ce que le
code calcule n'est pas arrondi.

Les classes d'un formulaire RDForms sont celles de RDForms, certains de leurs membres ont un autre nom ou d'autres valeurs, et son code lit les positions et les
tailles en pixels, celui d'un formulaire VB6 en twips et celui d'un UserForm en points. Le portage réécrit le code pour tout cela, dans le module du formulaire
et dans les autres qui l'utilisent, et liste les lignes qu'il a modifiées. Dans le code d'un formulaire VB6, où un pixel vaut 15 twips :

|Code|Réécrit|
|---|---|
|`cmdOK.Left = 120`|`cmdOK.Left = 8`|
|`cmdOK.Left = margin`|`cmdOK.Left = margin / 15`|
|`cmdOK.Width + 60`|`CSng(cmdOK.Width * 15) + 60`|
|`cmdOK.Move x, y`|`cmdOK.Move x / 15, y / 15`|
|`Dim box As VB.Label`|`Dim box As RDForms.Label`|
|`Controls.Add("VB.Label", "box")`|`Controls.Add("RDForms.Label", "box")`|
|`Text1.Text = "x"`|`Text1.Value = "x"`|
|`List1.ListIndex = 0`|`List1.SelectedIndex = 0`|
|`Check1.Value = vbChecked`|`Check1.Value = True`|
|`Image1.Stretch = True`|`Image1.PictureSizeMode = 1`|
|`Text1.Parent.Caption`|`Me.Caption`|
|`cmdOK.Default = True`|`Me.DefaultButtonName = "cmdOK"`|
|`If cmdOK.Cancel Then`|`If Me.CancelButtonName = "cmdOK" Then`|
|`Picture1.Align = vbAlignTop`|`Picture1.Dock = vbAlignTop`|
|`startX = X`, dans `Text1_MouseDown`|`startX = X * 15`|
|`Me.Scale`|`Me.ScaleMode = 1`|

Une valeur est réécrite là où le code donne à un membre un nombre, True, False ou une constante de la bibliothèque du formulaire. Une ligne d'un
formulaire VB6 qui lit un tel membre reste telle quelle, avec un avertissement, tout comme une ligne qui lui donne la valeur d'une variable.

Un formulaire RDForms nomme son bouton par défaut et son bouton d'annulation, et aucun bouton n'a de `Default` ni de `Cancel`. Dans un formulaire VB6 et dans un
UserForm, le portage écrit le nom du bouton dans le formulaire là où le code montre de quel bouton il s'agit : un bouton que le concepteur déclare, ou une
variable qui ne reçoit que de tels boutons du formulaire. `False` n'efface le nom que si c'est celui de ce bouton :

|Code|Réécrit|
|---|---|
|`cmdOK.Default = False`|`Me.DefaultButtonName = IIf(Me.DefaultButtonName = "cmdOK", "", Me.DefaultButtonName)`|
|`cmd(i).Default = True`|`Me.DefaultButtonName = "cmd(" & i & ")"`|
|`Set b = cmdOK`, puis `b.Default = True`|`Me.DefaultButtonName = b.Name`|

Un formulaire VB6 porté et ses PictureBox gardent leur `ScaleMode`, les twips là où le fichier n'en donne aucun. Le dessin, les extrémités d'une Line, et `X` et
`Y` dans les gestionnaires de la souris du formulaire et d'une PictureBox sont dans cette échelle, comme dans VB6 : ce code reste donc tel quel. Les
gestionnaires de la souris de tout autre contrôle reçoivent `X` et `Y` en pixels de RDForms, et en twips de VB6. Un Frame n'a pas d'échelle : les extrémités
d'une Line qu'il contient sont en pixels dans RDForms, et le portage les convertit.

#### L'unité de `Screen`

Le portage écrit les lignes qui lisent `Screen` pour l'unité du projet ([Projets VB6](vb6-projects.fr.md#lunité-de-screen)). Un projet RD-VBA est en pixels. Un
projet VB6 est en twips, à moins que son fichier de projet dise pixels ou que vous le portiez avec `--unit pixels`, qui l'écrit dans le fichier de projet :

|Code d'un formulaire VB6|En twips|En pixels|
|---|---|---|
|`Me.Left = (Screen.Width - Me.Width) / 2`|`Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30`|Tel quel.|
|`If Me.Width > Screen.Width Then`|`If CSng(Me.Width * 15) > VB.Screen.Width Then`|Tel quel.|
|`cmdOK.Left = Text1.Left + Text1.Width + 120`|`cmdOK.Left = (CSng(Text1.Left * 15) + CSng(Text1.Width * 15) + 120) / 15`|`cmdOK.Left = Text1.Left + Text1.Width + 8`|
|`n = Screen.Width`|`n = VB.Screen.Width`|`n = CSng(Screen.Width * 15)`|

En pixels, une ligne dont toutes les longueurs sont celles du formulaire, de ses contrôles ou de l'écran n'a pas à être convertie. Une variable garde les
twips qu'elle contenait avant le portage : une ligne qui en lit ou en affecte une est donc convertie dans les deux unités, comme une ligne qui lit le
`ScaleWidth` du formulaire, qui reste dans son échelle.

Le portage qui fait passer un projet VB6 en pixels change `Screen` pour tout le projet. Portez tous ses formulaires VB6 à la fois, en donnant à `rdc port`
le dossier du projet. Dans un projet qui en garde quelques-uns :

|Code|Ce que fait le portage|
|---|---|
|Une ligne d'un module qui lit `Screen`, comme `n = Screen.Width`|Il la réécrit : `n = CSng(Screen.Width * 15)`.|
|Une ligne d'un formulaire qui n'est pas porté, comme `Me.Left = (Screen.Width - Me.Width) / 2`|Il la laisse, avec un avertissement qui dit quoi écrire : les longueurs du formulaire sont encore en twips. `Screen.Width / Screen.TwipsPerPixelX` est juste dans les deux unités, et n'a pas d'avertissement.|
|Une ligne qui place avec `Screen` un formulaire tenu par une variable, comme `f.Left = (Screen.Width - f.Width) / 2`|Il la laisse, avec un avertissement. Elle est juste une fois tous les formulaires VB6 portés, et n'a alors pas d'avertissement.|

Un module que liste aussi un autre projet de l'espace de travail n'a qu'un texte pour les deux. Quand le portage qui fait passer un projet en pixels devrait le
réécrire, et que l'autre projet reste en twips, le portage est refusé et aucun fichier ne change. Tout autre portage réécrit le module. Si l'autre projet a des
formulaires à lui qui ne sont pas portés, et que ce que le portage écrit ne leur convient pas, un avertissement nomme le projet et le module : donnez à ce
projet sa propre copie du module, tel qu'il était avant le portage.

Un programme a le `Screen` du projet qui est exécuté. Quand ce projet en référence un autre, dont le code attend `Screen` en twips et le reçoit en pixels, ou
l'inverse, les lignes de celui-ci qui lisent `Screen` donnent un autre résultat. Le portage de l'un ou de l'autre a alors un seul avertissement, qui nomme le
projet exécuté, celui qu'il référence et les fichiers de ces lignes. Portez les deux dans la même unité, et tous leurs formulaires, car un formulaire VB6 qui
n'est pas porté attend des twips. `Screen` dans le code d'un formulaire RDForms est en pixels dans tous les projets, à moins d'être écrit `VB.Screen`.

`--unit` est refusé pour les twips dans un projet RD-VBA, et pour l'autre unité dans un projet qui a déjà un formulaire RDForms.

#### Les gestionnaires d'événements

Un contrôle RDForms déclenche `Changed` quand sa valeur change, `SelectionChanged` quand l'élément choisi d'une liste change, et `Validate` et `Validated`
quand le focus le quitte. Le portage déplace les gestionnaires de Change et de Click, et ceux de BeforeUpdate, AfterUpdate, Enter et Exit d'un UserForm, vers
l'événement que RDForms déclenche à leur place. Un gestionnaire que chaque déclenchement de cet événement représente est renommé, avec chacun de ses appels
dans tous les modules : `Text1_Change` devient `Text1_Changed`. Là où seuls certains déclenchements le représentent, le portage garde le gestionnaire sous
son nom suivi de `_Legacy`, qu'aucun événement RDForms n'atteint, avec chacun de ses appels, et écrit un gestionnaire de l'événement RDForms qui l'appelle quand
ils le représentent :

```vb
Private Sub Combo1_Changed()
    If Combo1.SelectedIndex = -1 Then Combo1_Change_Legacy
End Sub
```

Deux gestionnaires qui aboutissent au même événement sont gardés tous deux de la même façon, et appelés d'un seul gestionnaire, dans l'ordre où la
bibliothèque du formulaire les déclenchait : Change avant Click, et BeforeUpdate avant Exit, qui n'est pas appelé une fois `Cancel` à True. Le
`ByVal Cancel As MSForms.ReturnBoolean` d'un UserForm devient `Cancel As Boolean`. Le gestionnaire Click d'une ListBox d'un UserForm dont le `MultiSelect`
n'est pas 0 est gardé de la même façon, sous son nom suivi de `_Legacy`, et rien ne l'appelle : MS-VBA ne le déclenche jamais. Le gestionnaire Click d'une
ListBox de VB6 garde son nom, car RDForms déclenche Click pour une ListBox comme VB6 le fait.

Les gestionnaires des événements propres d'un formulaire RDForms commencent par `Form_`. Le portage renomme les gestionnaires d'un UserForm pour les événements
que RDForms déclenche, sauf celui de `Scroll`, avec chacun de leurs appels : `UserForm_Initialize` devient `Form_Initialize`, et
`UserForm_QueryClose` devient `Form_QueryUnload`. Les gestionnaires du clavier, de la souris et de `DblClick`, du formulaire ou d'un contrôle, reçoivent
les paramètres que RDForms leur donne, et `KeyCode.Value` devient `KeyCode`. RDForms donne `X` et `Y` à un gestionnaire de la souris d'un UserForm
en pixels, de 0,75 point chacun : le portage les multiplie donc par `0.75!` là où le code les lit. Le `!` leur garde le type Single :

|Code d'un UserForm|Réécrit|
|---|---|
|`UserForm_Click()`|`Form_Click()`|
|`UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)`|`Form_DblClick(Cancel As Boolean)`|
|`TextBox1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)`|`TextBox1_KeyDown(KeyCode As Integer, Shift As Integer)`|
|`startX = X`|`startX = X * 0.75!`|
|`Label1.Left = Label1.Left + X - startX`|`Label1.Left = (CSng(Label1.Left * 0.75) + (X * 0.75!) - startX) / 0.75`|

Une procédure à laquelle un gestionnaire passe `KeyCode`, `KeyAscii` ou `Cancel` est réécrite avec lui, dans tout module, là où elle déclare le paramètre comme
MSForms le fait. Ce qu'elle lui affecte atteint toujours le contrôle :

|Code d'un UserForm|Réécrit|
|---|---|
|`Sub Digits(ByVal key As MSForms.ReturnInteger)`|`Sub Digits(key As Integer)`|
|`If key.Value < 48 Then key.Value = 0`|`If key < 48 Then key = 0`|
|`Event Pressed(ByVal key As MSForms.ReturnInteger)`|`Event Pressed(key As Integer)`|

Un membre d'une interface est réécrit avec chaque procédure qui l'implémente, et un événement d'une classe avec ses gestionnaires. Ils restent tous tels quels,
avec un avertissement, là où l'un d'eux utilise le paramètre comme un objet ou reçoit autre chose. Tant qu'un autre UserForm n'est pas porté, seules
les procédures que seuls les gestionnaires du formulaire porté appellent sont réécrites : le portage du dernier formulaire réécrit les autres.

Un gestionnaire du clavier ou de double-clic reste tel quel, avec un avertissement qui donne l'en-tête à écrire, là où son code utilise `KeyCode`, `KeyAscii`
ou `Cancel` comme un objet, par exemple dans un bloc `With`, ou le passe à un paramètre qui n'est pas réécrit et qui n'est pas un nombre, une String,
un Boolean ou une Date passés `ByVal`. Il en va de même de celui que le code appelle en lui donnant autre chose qu'un tel paramètre d'un autre gestionnaire.
Un gestionnaire de la souris reste tel quel, avec le même avertissement, là où son code affecte `X` ou `Y`, ou passe l'un d'eux à un paramètre par lequel
il peut être affecté, et là où il en lit un et que le code l'appelle avec autre chose que le `X` ou le `Y` d'un autre gestionnaire : ces appels
donnent des points. Un gestionnaire de la souris d'un contrôle d'un formulaire VB6 reste tel quel pour les mêmes raisons. Il compile, et son avertissement donne
le facteur, 15.

`StartDrag X, Y` devient `StartDrag X * 0.75!, Y * 0.75!` là où chaque paramètre est `ByVal`, ou est un Single ou un Variant que sa procédure n'affecte jamais.
Le portage cherche les affectations dans les procédures du formulaire et des modules standard, et dans celles du même module auxquelles elles passent le
paramètre. Le gestionnaire reste aussi tel quel là où la procédure est celle d'un module de classe et le paramètre n'est pas `ByVal`, là où elle passe le paramètre par
référence hors de son module, et là où le portage ne peut pas l'analyser en entier, par exemple quand elle emploie un nom que le projet ne résout pas.

Le gestionnaire d'un événement que RDForms ne déclenche pas reste aussi tel quel, avec un avertissement : `Error`, `BeforeDragOver`, `BeforeDropOrPaste`,
`Layout`, `Zoom`, `AddControl`, `RemoveControl` et `DropButtonClick` de tout objet, `Scroll` d'un MultiPage, `DblClick` d'un CommandButton ou d'une
CheckBox, les événements de la souris d'une ComboBox, les événements du clavier d'un Frame, et `Click` d'un MultiPage ou d'un TabStrip. Il en va de même du
gestionnaire `Scroll` du formulaire ou d'un Frame : RDForms nomme l'événement `ViewScroll`, et donne ses distances en pixels.

Deux choses diffèrent quand ces gestionnaires s'exécutent dans RDForms. Mettre `KeyCode` à 0 dans le gestionnaire `KeyDown` d'un contrôle n'arrête pas la touche
: le contrôle la reçoit quand même, sauf une ScrollBar. Un `KeyAscii` de 0 dans son gestionnaire `KeyPress` n'écrit toujours rien. `Unload` ne met pas fin à une
instance du formulaire : `Form_Terminate` s'exécute quand aucune variable n'y fait plus référence, et `Form_Initialize` s'exécute une fois par instance. Un
formulaire affiché à partir d'une instance explicite, `With New Board`, exécute les deux chaque fois.

#### Les lignes avec un avertissement

Le portage ne réécrit l'utilisation d'un membre que là où il sait que l'objet est un formulaire ou un contrôle de RDForms : le formulaire porté, l'un de ses
contrôles, ou une variable dont la classe est celle de RDForms après le portage (ci-dessous). Il laisse telle quelle toute autre ligne que RDForms traite
autrement, et écrit un avertissement avec le fichier, la ligne, ce que le portage ne peut pas savoir et ce qu'il faut écrire à la place. Le numéro de ligne est celui du fichier porté.
Un avertissement sur la description du formulaire donne une ligne du `.frm`, tel qu'il était avant le portage. Les premiers mots d'un avertissement sur le code
disent ce que fait la ligne :

|Avertissement|Exemple|
|---|---|
|`Ne compile pas`|`InsideWidth`, dans une procédure d'un UserForm qui a une variable `ScaleWidth` : RDForms nomme ce membre `ScaleWidth`.|
|`Échoue à l'exécution`|`x.Text = "a"`, où `x` est un `Object` qui peut être un contrôle du formulaire : le `Text` d'une TextBox est `Value` dans RDForms.|
|`S'exécute, mais donne un autre résultat`|`x.Left = 120`, où `x` est un `Object` qui peut être un contrôle du formulaire : RDForms attend des pixels.|
|`Ne s'exécute jamais`|`UserForm_Scroll` : le gestionnaire est `Form_ViewScroll` dans RDForms. `ComboBox1_DropButtonClick` : RDForms ne déclenche pas cet événement.|

Dans un UserForm, le gestionnaire de clavier, de souris ou de double-clic d'un contrôle que le portage laisse tel quel ne compile pas s'il contient
quoi que ce soit et garde son ancien en-tête : RDForms passe les paramètres par référence. L'avertissement donne l'en-tête à écrire.
Un gestionnaire `BeforeDragOver`, `BeforeDropOrPaste` ou `Error` d'un contrôle qui contient quoi que ce soit ne compile pas non plus : RDForms ne déclenche
jamais ces événements. Retirez le gestionnaire ou son contenu.

Un formulaire RDForms a des membres que l'ancien n'a pas, comme `Zoom` dans un formulaire VB6 et `Refresh` dans un UserForm. Là où le code du formulaire
utilise l'un de ces noms pour un élément qui n'appartient pas au formulaire, comme une procédure d'un module, le portage écrit devant le nom de ce qui le déclare,
comme dans `Module1.Refresh`. Là où aucun nom écrit devant ne l'atteint, la ligne a un avertissement, et une variable non déclarée qui porte l'un de ces noms
en a un aussi. Une procédure du formulaire nommée comme un événement que seul le contrôle RDForms a, comme `Text1_Validated`, s'exécute quand le contrôle le
déclenche, et a un avertissement. Il en va de même d'une procédure d'un UserForm nommée `Form_Load`.

Voici les lignes à chercher dans un formulaire VB6 :

- La `Value` d'une CheckBox est True, False ou Null, là où VB6 a 1, 0 et 2. `If Check1.Value = 1` n'est jamais vrai.
- Un gestionnaire `DblClick`, du formulaire ou d'un contrôle, prend `Cancel As Boolean`. Le portage l'écrit dans un gestionnaire `Private` qu'aucun code
  n'appelle et qui n'a pas déjà un `Cancel`. Tout autre a un avertissement : tant que son en-tête n'est pas changé, il ne compile pas, ou ne s'exécute
  jamais s'il ne contient rien.
- Le `Parent` d'un contrôle est ce qui le contient directement, comme un Frame, là où VB6 donne le formulaire. Le portage écrit le formulaire là où il connaît le contrôle.
- Une HScrollBar et une VScrollBar sont toutes deux une `RDForms.ScrollBar`. Le code qui les distingue par `TypeOf` ou `TypeName` teste plutôt
  l'`Orientation` : 1 est horizontale, et 0 est verticale.
- Un gestionnaire d'un événement que RDForms ne déclenche pas, comme `Text1_DragDrop` ou `List1_ItemCheck`, ne s'exécute jamais.
- Une ProgressBar ne déclenche pas `Click`, et n'a pas de `Scrolling`.
- La position et la taille d'un contrôle restent telles qu'elles sont écrites quand le formulaire ou son code choisit un `ScaleMode` autre que les twips.
  Elles sont justes quand chaque échelle est en pixels et qu'aucun code ne la change, et ont un avertissement sinon.
- `Default` et `Cancel`, là où le portage ne peut pas savoir de quel bouton de quel formulaire parle la ligne, comme un élément d'un tableau que contient une
  variable. Il en va de même d'un formulaire que donne une fonction, quand le portage devrait appeler la fonction de nouveau, et d'un formulaire que contient
  une variable de module, dans un bloc `With` sur le bouton. Donnez plutôt le nom du bouton au `DefaultButtonName` ou au `CancelButtonName` du formulaire.
- `Align`, donné à une variable, quand un Frame ou une PictureBox du formulaire contient une PictureBox ou un autre contrôle qui a un `Align`. `Align` n'y
  déplace rien dans VB6, et `Dock` y ancre le contrôle. Si le code nomme un tel contrôle, le portage laisse la ligne, qui continue de ne rien déplacer.
- Un `ZOrder` qui met un Label, une Image, une Shape ou une Line par-dessus les autres contrôles de son conteneur, ou un autre contrôle par-dessous eux. VB6
  montre toujours ces quatre sortes sous les autres. RDForms met un contrôle par-dessus ou par-dessous n'importe quel autre.
- `Load` d'un élément d'un tableau de contrôles, et `Controls.Add`. Le nouveau contrôle est par-dessus les autres dans RDForms. Dans VB6, un nouveau Label ou
  une nouvelle Image est sous les autres Label et Image. Le formulaire a un seul avertissement pour ceux-ci et pour `ZOrder`, qui les énumère.
- Un contrôle qui chevauche deux contrôles ancrés, par-dessus le premier et par-dessous le second. Un formulaire RDForms empile ses contrôles ancrés dans
  l'ordre où ils s'ancrent : il ne peut pas toujours montrer les deux comme VB6. L'avertissement nomme le contrôle et le contrôle ancré que RDForms empile dans
  l'autre sens.
- Une PictureBox que le code crée avec `Controls.Add` est en pixels dans RDForms, et en twips dans VB6. Le portage donne la valeur 1 à son `ScaleMode` sur la
  même ligne, là où la PictureBox est donnée à une variable ou a un nom que le portage peut écrire de nouveau. Toute autre a un avertissement.

#### Les membres d'un UserForm

Dans un UserForm, le portage déplace les gestionnaires de Change, Click, BeforeUpdate, AfterUpdate, Enter et Exit, ceux du formulaire lui-même et ceux du
clavier, de la souris et du double-clic comme décrit plus haut, et donne aux membres du formulaire et de ses contrôles les noms et les valeurs de RDForms.
Un pixel vaut 0,75 point :

|Code|Réécrit|
|---|---|
|`TextBox1.ControlTipText = "x"`|`TextBox1.ToolTipText = "x"`|
|`TextBox1.Left = 120`|`TextBox1.Left = 160`|
|`TextBox1.Left = margin`|`TextBox1.Left = margin / 0.75`|
|`TextBox1.Width + 6`|`CSng(TextBox1.Width * 0.75) + 6`|
|`TextBox1.Move 6, 6`|`TextBox1.Move 8, 8`|
|`Me.InsideWidth`|`CSng(Me.ScaleWidth * 0.75)`|
|`TextBox1.TextAlign = fmTextAlignRight`|`TextBox1.Alignment = 1`|
|`If TextBox1.TextAlign = 3 Then`|`If TextBox1.Alignment = 1 Then`|
|`ListBox1.ListStyle = fmListStyleOption`|`ListBox1.CheckBoxes = True`|
|`ComboBox1.List = Array("a", "b")`|`ComboBox1.ItemsSource = Array("a", "b")`|
|`rows = ListBox1.List`|`rows = ListBox1.ItemsSource`|
|`Dim box As MSForms.TextBox`|`Dim box As RDForms.TextBox`|
|`Controls.Add("Forms.Label.1", "box")`|`Controls.Add("RDForms.Label", "box")`, avec un avertissement|

Dans un UserForm, le portage réécrit aussi les nombres et les constantes de MSForms auxquels le code compare un tel membre : avec `=`, avec `<>` ou dans un
`Select Case`. La ligne reste telle quelle, avec un avertissement qui donne les anciennes et les nouvelles valeurs, là où le membre reçoit une variable, une
constante du projet ou une expression, ou est comparé à l'une d'elles, là où il est comparé avec `<` ou `>` ou à un intervalle, et là où sa valeur va à une
variable ou à une procédure. RDForms n'a que les effets plat et enfoncé, pas les effets en relief, gravé et bosselé : une ligne qui
donne l'un de ceux-ci reste telle quelle, avec un avertissement, comme une ligne qui lit `SpecialEffect`, sauf
pour une CheckBox ou un OptionButton, qui n'ont que les effets plat et enfoncé.

`ItemsSource` représente toutes les rangées d'un `ListBox` ou d'un `ComboBox` à la fois. Il prend un tableau d'une dimension, ou de deux avec les rangées en
premier, et en donne un de deux dimensions, à partir de 0. Un `List` avec un index, comme `ListBox1.List(0)`, garde son nom.
Le `List` d'une liste vide vaut `Null` dans MSForms, et son `ItemsSource` vaut `Empty` dans RDForms : `IsNull` y vaut `False`, et le portage ne donne aucun
avertissement. Ces lignes restent telles quelles, avec un avertissement :

- Un `List` sans index là où le portage ne peut pas déterminer la classe de l'objet, comme une variable `Object` ou un contrôle dont le code calcule le nom.
- Un `Column` sans index d'un `ListBox` ou d'un `ComboBox`, comme dans `ListBox1.Column = values`. Son tableau a les colonnes en premier,
  et RDForms n'a pas de `Column`.

#### Les classes dans les autres modules

Les classes de la bibliothèque d'un formulaire, comme `MSForms.TextBox` et `VB.TextBox`, sont réécrites dans chaque module du projet, de même que les membres
et les longueurs des variables, des paramètres, des fonctions et des champs d'enregistrement déclarés de l'une d'elles. Le moment dépend des autres formulaires :

|Projet|Classes dans les autres modules|
|---|---|
|Il ne reste aucun autre formulaire de la même sorte|Réécrites : `Public Sub Fit(box As MSForms.TextBox)` devient `Public Sub Fit(box As RDForms.TextBox)`.|
|Un autre formulaire de la même sorte n'est pas encore porté|Gardées, avec un avertissement, car la variable peut contenir un contrôle de ce formulaire. Le portage du dernier formulaire les réécrit.|

Un `ListBox` que le code nomme seul, comme contrôle du formulaire ou comme variable, reçoit le nom de sa valeur seulement là où le code lit ou affecte cette valeur :

|Code|Réécrit|
|---|---|
|`text = list`, `Debug.Print list`, `If list = "a" Then`|`list.SelectedValue`|
|`If list Is Nothing Then`, `all.Add list`, `TypeName(list)`|Gardé : le code utilise l'objet.|
|`item.Attach list`, où `item` est un `Object`|Gardé, avec un avertissement : le portage ne peut pas savoir si `Attach` lit la valeur.|

Vérifiez à la main chaque `IsNull` d'un `ListBox` que le code atteint autrement que par le nom du contrôle ou une variable `ListBox`, par exemple par une
`Collection`, une variable `Object`, `Variant` ou `Control`, `Me("List1")` ou `Controls("List" & i)`. Quand rien n'est choisi, il vaut `True` dans MSForms et
`False` dans RDForms, et le portage ne donne aucun avertissement à cet endroit.

Un `MultiPage` ou un `TabStrip` nommé seul représente ses pages ou ses onglets :

|Code|Réécrit|
|---|---|
|`book(0).Caption`, où `book` est un `MultiPage`|`book.Pages(0).Caption`|
|`strip(0).Caption`, où `strip` est un `TabStrip`|`strip.Tabs(0).Caption`|
|`item = book`, où `item` est un `Variant`|Gardé, avec un avertissement : RDForms donne là l'index sélectionné.|

Une fois le dernier UserForm d'un projet porté, le projet n'utilise plus MSForms, et chaque nom de cette bibliothèque devient celui de RDForms :

|Code|Réécrit|
|---|---|
|`Dim box As TextBox`|`Dim box As RDForms.TextBox`, sauf si le projet a une classe nommée `TextBox`|
|`If TypeOf item Is MSForms.CheckBox Then`|`If TypeOf item Is RDForms.CheckBox Then`, quelle que soit la déclaration de `item`|
|`Dim edge As MSForms.fmBorderStyle`|`Dim edge As RDForms.fmBorderStyle`|
|`edge = MSForms.fmBorderStyleSingle`|`edge = RDForms.fmBorderStyleSingle`|

`rdc port` retire alors la référence à MSForms du `.rdproj`, sauf si le code nomme encore la bibliothèque. Portez ensemble tous les UserForms d'un projet, en
donnant son dossier à `rdc port`. Une variable RDForms ne prend aucun contrôle d'une feuille de calcul : le `Set` déclenche l'erreur 13 (Incompatibilité de
type), et un `TypeOf` d'une classe de RDForms est False pour un tel contrôle.

Ceux-ci ont un avertissement :

- Un nom que RDForms n'a pas, comme `MSForms.IReturnBoolean`. Il reste tel quel, et la référence aussi.
- Un `New` d'une police ou d'un `DataObject`. Il est réécrit, mais RDForms ne crée ni l'une ni l'autre avec `New` : réglez les membres du `Font` d'un
  contrôle, et utilisez `Clipboard` pour le texte du presse-papiers.
- Un `Declare` de `ConnectToConnectionPoint`, qui relie les événements d'un contrôle par l'identificateur d'une interface. Les contrôles de RDForms n'ont
  pas une telle interface : déclarez plutôt une variable `WithEvents` pour chaque contrôle.

Le fichier du formulaire porté a aussitôt les noms de RDForms, même quand d'autres formulaires ne sont pas portés, comme `As RDForms.TextBox` pour
`As MSForms.TextBox`. Le code d'un formulaire qui n'est pas porté ne peut alors pas passer ses contrôles de MSForms à une procédure du formulaire porté.

Une classe sans bibliothèque devant elle, comme `As Control` ou `As TextBox`, est celle de RDForms dès qu'un projet qui utilise MSForms a un formulaire porté.
Partout où la classe reste celle de MSForms, même dans les UserForms qui ne sont pas portés, le portage écrit `MSForms.` devant elle.

Le portage ne change pas un autre projet que l'espace de travail référence : là où ses membres publics prennent ou renvoient des contrôles de MSForms, portez le
code de ce projet à la main.

Une variable `WithEvents` dont la classe est réécrite a aussi ses gestionnaires réécrits, dans tout module, comme ceux des contrôles du formulaire. Tant qu'un
autre formulaire n'est pas encore porté, un module de classe garde aussi ses gestionnaires. Chacun de ceux que RDForms traite autrement a un avertissement, avec
l'en-tête à écrire pour un contrôle d'un formulaire porté.

#### Les contrôles ajoutés et `Show`

RDForms ajoute un contrôle masqué et ne lui donne pas de nom, et son `Controls.Add` prend le conteneur comme troisième argument, là où celui d'un UserForm prend
`Visible`. Le portage réécrit le ProgID, et l'avertissement dit ce qui reste à faire : `Me.Controls.Add("Forms.Label.1")` a besoin d'un nom, puis de
`Visible = True` sur le contrôle. Le `Controls` d'un formulaire RDForms contient aussi les contrôles de ses cadres et de ses pages. Les longueurs et les ProgID
qui passent par le `Controls` d'un `Frame` ou d'une `Page` gardent leurs avertissements.

Dans un UserForm, le portage avertit aussi, une seule fois pour le formulaire, pour un `ZOrder` ou un `Controls.Add` qui atteint une autre sorte de contrôle,
car Microsoft Forms montre toujours un ListBox par-dessus tous les autres contrôles, et un Frame ou un MultiPage par-dessus tous sauf un ListBox. Il avertit
pour l'`InsideWidth` et l'`InsideHeight` d'un Frame ou d'une Page, qui n'a ni l'un ni l'autre dans RDForms, et pour tout autre membre que RDForms traite
autrement.

Le `Show` d'un UserForm attend que le formulaire soit fermé ou masqué, sauf si son `ShowModal` est à False. Le `Show` d'un formulaire RDForms n'attend pas. Pour
que le code attende encore, le portage écrit `Board.Show` sous la forme `Board.Show vbModal`. Un `Show` avec un argument reste tel quel, comme le `Show` d'un
UserForm dont le `ShowModal` est à False. Un `Show` sans argument, d'un objet qui peut être le formulaire, a un avertissement. Dans du
nouveau code, affichez un formulaire à partir d'une instance explicite : `With New Board`, puis `.Show vbModal`.

#### Ce qui n'est pas porté

Un gestionnaire que le portage ne peut pas déplacer, par exemple parce que le module utilise déjà son nouveau nom, reste tel quel, avec un avertissement.
Une chaîne qui nomme un gestionnaire renommé, comme dans `CallByName Me, "Check1_Click", VbMethod`, reste aussi telle quelle, avec un avertissement.

Un UserForm dont le `.frx` est introuvable, illisible ou pas nommé est porté sans aucun contrôle, et un avertissement dit comment le porter de nouveau.

Un formulaire est refusé, et rien n'y change, quand un module de son projet a une erreur de syntaxe, quand un `.rdform` ou un `.xaml` de son nom existe, ou
quand le formulaire ne peut pas être lu. Un `MDIForm`, un `UserControl` et une `PropertyPage` ne sont pas portés.

Un formulaire refusé n'empêche pas de porter les autres. La dernière ligne donne le nombre de formulaires portés et d'avertissements. Le code de sortie est 0
quand chaque formulaire a été porté, avec ou sans avertissement, et 1 sinon. Aucune commande ne ramène un formulaire porté à un `.frm` : validez d'abord le
projet dans votre gestionnaire de versions.

#### Depuis l'éditeur

Dans un éditeur connecté à RDCore, ouvrez le `.frm` et choisissez l'action de source **Porter vers RDForms**. Elle porte ce seul formulaire, comme le fait
`rdc port`. Enregistrez d'abord le formulaire : s'il a des modifications non enregistrées, il est refusé.

Un message donne le nombre d'avertissements, et la sortie RDCore contient chacun d'eux, avec son fichier et sa ligne quand il a une ligne. Les modifications
sont faites dans l'éditeur, qui peut enregistrer les fichiers lui-même : enregistrez ceux qui ne le sont pas encore.

Un formulaire est aussi refusé quand son texte dans l'éditeur n'est pas celui de son fichier. Cela se produit quand l'éditeur lit le fichier dans un autre
encodage : les lettres accentuées s'affichent mal. Rouvrez le fichier avec l'encodage que nomme le message, sans l'enregistrer, puis portez-le.

Si l'éditeur ne fait qu'une partie des modifications, un message le dit : annulez cette partie.

### Installer la plateforme

`rdc install` installe la plateforme d'où il est lancé, comme une archive de version que vous avez décompressée, pour votre compte d'utilisateur.
Le complément de l'IDE installe la plateforme au même endroit : chacun utilise ce que l'autre a installé.

- Il copie la plateforme dans `RDCore/Platform/versions/<version>/` de votre dossier de données d'application locales : `%LOCALAPPDATA%` sous
  Windows, `~/.local/share` sous Linux, `~/Library/Application Support` sous macOS. Une version déjà installée n'est pas copiée de nouveau, et
  aucune version n'est supprimée.
- Il copie dans cette version chaque extension installée dans la version courante qu'elle peut exécuter : une extension construite sur un
  RDCore.SDK compatible, pour le même système. Il nomme chaque extension qu'il laisse de côté, qui reste dans la version où elle a été installée.
- Il fait de cette version la version courante, à moins que la version courante soit plus récente.
- Il met le `rdc` de la version courante dans votre PATH, à la place de celui d'une version antérieure. Sous Windows, il ajoute le dossier
  de la version à votre `Path` d'utilisateur. Sous Linux et macOS, il crée le lien `~/.local/bin/rdc` vers celui-ci; quand
  `~/.local/bin` n'est pas dans votre PATH, il ajoute à `~/.profile` (Linux) ou à `~/.zprofile` (macOS) un bloc de lignes qui l'y met. Ouvrez un
  nouveau terminal pour l'utiliser.

|Option|Ce qu'elle fait|
|---|---|
|`--path-only`|Met seulement le `rdc` de la version courante dans votre PATH.|
|`--no-modify-path`|Installe la plateforme sans modifier votre PATH ni votre profil.|

Le code de sortie indique comment s'est passée l'installation :

|Code de sortie|Signification|
|---|---|
|`0`|La plateforme est installée.|
|`1`|Elle ne l'est pas : le dossier d'où `rdc` est lancé n'est pas une plateforme complète, aucune version n'est installée (`--path-only`), ou `~/.local/bin/rdc` est un de vos propres fichiers. Le message indique lequel.|
|`2`|Les options ne sont pas valides.|

### Installer une extension

`rdc install <package>` installe un paquet d'extension dans la plateforme d'où `rdc` est lancé. Le paquet est refusé, et rien n'est écrit, à
moins que :

- la plateforme autorise l'extension : `rdc config Platform.Extensions.Allowed <title>`;
- l'extension soit construite sur un RDCore.SDK que la plateforme peut exécuter, pour le système de la plateforme;
- ses fichiers soient ceux que liste son manifeste, chacun inchangé.

Une version plus récente remplace celle qui est installée, et une version antérieure ne s'installe qu'avec `--force`. L'extension que fournit
la plateforme ne s'installe pas d'un paquet. `rdc uninstall <title>` retire une extension installée. Quand l'extension est en cours
d'utilisation, aucune des deux commandes ne la modifie : arrêtez la plateforme, puis réessayez.

|Code de sortie|Signification|
|---|---|
|`0`|L'extension est installée, ou retirée.|
|`1`|Elle ne l'est pas : le dossier d'où `rdc` est lancé n'est pas une plateforme complète, ou le paquet ou l'extension est refusé. Le message indique pourquoi.|
|`2`|Les options ne sont pas valides.|

### Ouvrir une session dans la place de marché

> [!NOTE]
> **Pas encore offerte.** Cette commande arrive avec la place de marché des extensions. D'ici là, `rdc login` le dit et se termine. Rien d'autre dans `rdc` ne demande de compte.

`rdc login` ouvre votre navigateur à la page d'ouverture de session de Microsoft et attend votre retour, cinq minutes au plus. Ctrl+C annule. Une session
ouverte avec un autre compte remplace la première. Aucune autre commande n'ouvre de session.

`rdc login --device` est pour une machine sans navigateur. Elle affiche une adresse et un code, que vous tapez dans un navigateur sur n'importe quelle machine.

> [!WARNING]
> Ne tapez qu'un code que vous avez demandé vous-même. Un code que quelqu'un d'autre vous envoie ouvre sa session avec votre compte.

La session est gardée dans le stockage protégé du système, et jamais dans un simple fichier :

|Système|Stockage|
|---|---|
|Windows|Un fichier de `%LOCALAPPDATA%\RDCore\Marketplace` que seul votre compte Windows peut déchiffrer.|
|macOS|Votre trousseau d'accès.|
|Linux|Votre trousseau, par `libsecret`.|

Sur un système sans stockage protégé qui fonctionne, comme un système Linux sans trousseau, `rdc login` vous avertit et vous fait quand même ouvrir la
session. Elle ne garde rien et se termine avec le code 1.

`rdc logout` la retire de cette machine, avec ou sans réseau. Votre navigateur peut garder sa session Microsoft ouverte.

|Code de sortie|Signification|
|---|---|
|`0`|Votre session est ouverte ou, pour `rdc logout`, aucune ne l'est sur cette machine.|
|`1`|Il n'y a pas encore de place de marché, ou l'ouverture de session a échoué, a été annulée, ou la session n'a pas pu être gardée ou retirée. Le message dit lequel.|
|`2`|Les options ne sont pas valides.|

### Publier une extension

`rdc publish-ext <project> --title <Title>` fait le paquet d'une extension à partir de son projet hôte, le `.csproj` ou le dossier qui le
contient. Il exécute `dotnet publish` pour un système, dépendant du framework, écrit le manifeste de l'extension comme le fait
`rdc describe-ext`, et emballe le dossier publié dans `<Title>-<version>-<rid>.zip`. Le titre est le nom du dossier de l'extension sous le
dossier `Extensions` de la plateforme. Contrairement à `describe-ext`, la commande emballe une extension construite sur n'importe quelle version de RDCore.SDK : la plateforme qui installe le paquet la vérifie.

|Option|Effet|
|---|---|
|`--rid <rid>`|L'identificateur d'exécution pour lequel publier, comme `linux-x64`. Par défaut, celui de cette machine.|
|`--configuration <name>`|La configuration de build. Par défaut, `Release`.|
|`--output <folder>`|Le dossier où le paquet est écrit. Par défaut, le dossier courant.|
|`--description <text>`|La description du manifeste. Par défaut, celle de l'assembly.|
|`--install`|Installe le paquet dans la plateforme d'où `rdc` est lancé, une fois écrit, comme le fait `rdc install <package>`.|
|`--force`|Avec `--install`, installe le paquet par-dessus une version plus récente.|
|`-- <arguments>`|Les arguments qui suivent `--` vont à `dotnet publish`, comme des propriétés `-p:`.|

|Code de sortie|Signification|
|---|---|
|`0`|Le paquet est écrit et, avec `--install`, installé.|
|`1`|Il ne l'est pas : le projet est introuvable, ou `dotnet publish`, le manifeste ou l'emballage échoue. Le message indique lequel. Avec `--install`, le code de sortie est celui de `rdc install <package>`.|
|`2`|Les options ne sont pas valides.|

---
[ACCUEIL](index.fr.md) • [HOME](index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.html) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.html) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
