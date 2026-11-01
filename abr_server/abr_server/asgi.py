import os

os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'abr_server.settings')

import django
from django.conf import settings

django.setup()

from django.urls import path
from channels.auth import AuthMiddlewareStack
from channels.routing import ProtocolTypeRouter, URLRouter
from abr_server.messenger import ClientMessenger


application = ProtocolTypeRouter({
    'websocket': AuthMiddlewareStack(
        URLRouter([
            path('ws/', ClientMessenger),
        ])
    )
})
