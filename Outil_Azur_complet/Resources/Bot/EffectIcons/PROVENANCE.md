# EffectIcons : images du client utilisées par le bot

Source : `clips/effectsicons.swf (exports Icon_<c>, Icon+, icon-, Icon*)` du client Dofus 1.34 remis par l'utilisateur (`04 - Dofus 1.34 - Qu'Tan et Ilyzaelle`). Les SWF ne sont pas versionnés ; seuls ces PNG, qui en sont dérivés, le sont.

Usage : Icônes des effets de combat (lot X10 : fiche d'un combattant `PlayerInfos`, icônes au-dessus d'un combattant survolé) : `Icon_<c>` où `c` est la caractéristique de l'effet (`c` de `effects_fr`), 16 × 16 dans le client. `EffectIcon.initialize` recolore l'instance `_mcbackground` par `Color.setRGB` selon l'opérateur de l'effet (`o` : « + » 0x0000FF, « - » 0xFF0000, « * » 0x00FF00, blanc sinon) et pose le signe `Icon+`, `Icon-` ou `Icon*` en (1, 1). `<c>.png` est l'icône sans ce fond, `<c>_fond.png` le fond seul dans le même cadre (à teinter), `plus.png`, `moins.png` et `fois.png` les trois signes ; `EffectIconArt` les compose. L'export `IconQte` du SWF est vide et n'est pas rendu.

Fichiers : `EffectIcons/<c>.png + EffectIcons/<c>_fond.png, EffectIcons/plus.png, EffectIcons/moins.png, EffectIcons/fois.png` — 41 PNG (79 fichiers écrits), 0.1 Mo. Copiés à côté de l'exécutable dans `ressources/Bot/EffectIcons` par la cible `CopyBotAssets` du projet ; lus par `Outil_Azur_complet/Bot/ClientAssets.cs` (`ClientAssets.Get("EffectIcons", nom)`, nom relatif sans `.png`), qui renvoie `null` si un fichier manque ou est illisible.

Outil : `tools/client-analysis/exporter_icons.py` (`swfsvg` 0.2.6, cairosvg, Pillow) : rendu SVG par `swfsvg` (nom d'export ; calques obtenus en retirant ou en gardant seule l'instance `_mcbackground` d'une copie du SWF ; échelle 2), PNG par cairosvg, magenta pur rendu transparent, palette de 256 couleurs quand l'écart moyen par canal reste sous 4,5/255 sur les pixels visibles.

Commande exacte (depuis la racine du dépôt) :

```sh
python3 tools/client-analysis/exporter_icons.py --client "<client 1.34>" --sortie Outil_Azur_complet/Resources/Bot --familles EffectIcons
```

Date : 2026-11-10.

Les illustrations conservent les droits de leurs titulaires d'origine, comme celles de `../Selection` et `../Client`.
