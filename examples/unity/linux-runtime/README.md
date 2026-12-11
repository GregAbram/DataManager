# Running a Unity Linux player on Rocky/RHEL 9

Unity 6's Linux player (`UnityPlayer.so`, 6000.3) needs glibc 2.35. Rocky and
RHEL 9, which the TACC display walls run, have 2.34, so a player built with
**Tools > Example > Build Linux** exits at once with:

```
UnityPlayer.so: /lib64/libm.so.6: version `GLIBC_2.35' not found
```

This folder's image is an Ubuntu 24.04 runtime holding only the libraries a
player loads. Apptainer runs the player from the host inside it, bringing in
the host's NVIDIA driver (`--nv`), the X display and your home directory. One
image serves every player; rebuilding a player doesn't touch it.

## Build the image

On any machine with Docker (x86_64), from this folder:

```bash
docker build --platform linux/amd64 -t unity-linux-runtime:24.04 .
docker save unity-linux-runtime:24.04 -o unity-runtime.tar
```

Copy `unity-runtime.tar` to the Linux machine and convert it (no root needed):

```bash
apptainer build unity-runtime.sif docker-archive://unity-runtime.tar
```

## Run a player

```bash
DISPLAY=:0 apptainer exec --nv unity-runtime.sif ./PVLinkExample.x86_64
```

The player finds a store and its settings in your home directory as usual
(`~/.config/unity3d/DefaultCompany/<product>/store`). ALSA errors about a
missing sound card are harmless.

The display must be one your user may draw on, and its screen must be awake:
with the monitor in power saving, the NVIDIA driver and GNOME's compositor
draw about one frame a second. `xset s off -dpms` keeps it awake.

Tested on rattler-dev (Rocky 9.2, GTX 980 Ti, driver 535): the PVLink example
showed a store through its own DataManager, rendering on the GPU.
