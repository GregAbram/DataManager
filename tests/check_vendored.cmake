# abr_server's Docker build sees only its own folder, so it keeps a copy of
# DMLink.py with a short header. Fails if the copy no longer contains the original.
file(READ "${ORIGINAL}" original)
file(READ "${VENDORED}" vendored)
string(FIND "${vendored}" "${original}" position)
if(position EQUAL -1)
  message(FATAL_ERROR "${VENDORED} is out of step with ${ORIGINAL}")
endif()
