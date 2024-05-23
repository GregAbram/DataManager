# ABR Server

The ABR Server manages the ABR user interface.  It presents a web service (at **localhost:8000**, by default) that the user can connect a browser to, and an interface to potentially multiple **ABREngine** instances by sockets and web sockets.

## Installation - Docker

The Dockerfile in the root directory shows the minimal host system.   The requirements.txt file indicates the python components that will be requires.

The simplest way to run this is to build and run a Docker container:

    docker build -t {name} .

And then use the included run script (after changing the hard-coded name):

    ./run.sh {media path}

Need a run.bat for Windows.

## Installation - Not Docker

If you insist on running this _outside_ a container, you'll need to first make sure all the dependencies are ready.  Then you'll need to tell it where to find the media files; this is the MEDIA_PATH variables in {root}/abr_server/settings.py.   Iin the root directory run:

    python3 manage.py collectstatic
    python3 manage.py migrate
    python3 manage.py runserver 0.0.0.0:8000

Note that you can also run the django app using an alternative web server; see django docs for pointers.
