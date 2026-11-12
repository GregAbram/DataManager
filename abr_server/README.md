# ABR Server

The ABR Server manages the ABR user interface.  It presents a web service (at **localhost:8000**, by default) that the user can connect a browser to, and an interface to potentially multiple **ABREngine** instances by sockets and web sockets.

## Installation - Docker

The image supplies Ubuntu, Python and the packages in `requirements.txt`
(see the `Dockerfile`). The code that runs is this folder, mounted into the
container, so changes to it need no rebuild; restart the container to pick
them up (`docker restart abr`). Rebuild the image only when `requirements.txt`
or the `Dockerfile` changes.

Use the published image, which Docker downloads on first use, or build it:

    docker build -t abr_server .

Then start it from this folder, giving the media folder, the store the
DataManager serves (`../media` by default) and the image (`gregabram/abr_server`
by default):

    ./run.sh ../media abr_server

On Windows, from the repository's root in PowerShell:

    docker run -d --name abr -p 8000:8000 -v "$PWD\abr_server:/usr/local/abr_server" -v "$PWD\media:/media" abr_server

Open <http://localhost:8000>. `abr_server.cfg` says where the DataManager is;
from inside Docker, the computer it runs on is `host.docker.internal`. To stop
it, `docker rm -f abr`. `build.sh` builds and pushes the published image
(`gregabram/abr_server`), for its maintainer.

The full walk-through is in the repository's `USER_GUIDE.md`, under Part 3: ABR.

## Installation - Not Docker

If you insist on running this _outside_ a container, you'll need to first make sure all the dependencies are ready.  Then you'll need to tell it where to find the media files; this is the MEDIA_PATH variables in {root}/abr_server/settings.py.   Iin the root directory run:

    python3 manage.py collectstatic
    python3 manage.py migrate
    python3 manage.py runserver 0.0.0.0:8000

Note that you can also run the django app using an alternative web server; see django docs for pointers.
