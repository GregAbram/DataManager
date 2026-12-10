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

## Secret key

Django signs sessions and CSRF tokens with a secret key, which is not in the
repository. `settings.py` takes it from the `ABR_SERVER_SECRET_KEY`
environment variable when that is set. Otherwise it makes a random key on the
first start and keeps it in `.secret_key` in this folder, readable only by its
owner, so it stays the same across restarts. Git and Docker builds ignore that
file, so it never reaches the repository or a published image.

There is nothing to set up for a laptop. To give a server a key of your own:

    docker run -d --name abr -p 8000:8000 -e ABR_SERVER_SECRET_KEY='<a long random string>' ...

Deleting `.secret_key` makes a new key on the next start, which ends existing
browser sessions. `settings.py` also has `DEBUG = True` and accepts any host
name, which suit a server on your own computer; turn `DEBUG` off and list the
host names before running it where others can reach it.

## Installation - Not Docker

If you insist on running this _outside_ a container, you'll need to first make sure all the dependencies are ready.  Then you'll need to tell it where to find the media files; this is the MEDIA_PATH variables in {root}/abr_server/settings.py.   Iin the root directory run:

    python3 manage.py collectstatic
    python3 manage.py migrate
    python3 manage.py runserver 0.0.0.0:8000

Note that you can also run the django app using an alternative web server; see django docs for pointers.
