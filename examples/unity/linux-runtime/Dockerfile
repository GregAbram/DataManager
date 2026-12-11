# A runtime for Unity 6 Linux players on hosts whose glibc is too old for them
# (Unity 6000.3's UnityPlayer.so needs glibc 2.35; Rocky/RHEL 9 has 2.34).
# It holds only the libraries a player loads, not the player: run a player
# from the host with Apptainer, which brings the host's NVIDIA driver (--nv)
# and X display in. See README.md here.
FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      libcairo2 libpango-1.0-0 libpangocairo-1.0-0 libglib2.0-0t64 libdbus-1-3 \
      libwayland-client0 libwayland-cursor0 libwayland-egl1 libxkbcommon0 \
      libx11-6 libx11-xcb1 libxcursor1 libxext6 libxinerama1 libxi6 libxrandr2 \
      libxss1 libxxf86vm1 libxrender1 \
      libgl1 libegl1 libgles2 libopengl0 libglvnd0 libvulkan1 \
      libasound2t64 libpulse0 libudev1 \
      fontconfig fonts-dejavu-core ca-certificates \
    && rm -rf /var/lib/apt/lists/*
