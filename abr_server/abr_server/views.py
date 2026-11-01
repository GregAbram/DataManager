import os
import json
import fnmatch
import numpy as np
from django.shortcuts import redirect
from django.views.decorators.csrf import csrf_exempt
from django.http import HttpResponse, JsonResponse
from django.conf import settings

DATA_CACHE = {}

def test(request):
    return HttpResponse('Nothing to see here; this URL is for computers')

