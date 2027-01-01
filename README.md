# Project Workspace Toolkit

Three Windows utilities built as C#/.NET single-file executables:

- `workspace-tree.exe` creates the workspace folder structure in the directory
  where the `.exe` file is located.
- `git-version.exe` works in the directory where the `.exe` file is located. If no
  repository exists, the program runs `git init` in that directory, then creates
  the next `vN` commit. Place the `.exe` in the root folder you want to manage;
  the program also runs `git add .` in that folder.
- `context-menu-rename.exe` installs or removes the Explorer context menu.
  Run it without arguments to toggle the installation; this feature is supported only on Windows.
- `dev-clearner.exe` reads cleanup rules from `setting.json`. It only previews by default; add `--apply` to delete files.
