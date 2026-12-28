#pragma once
#include <windows.h>
#include <string>

namespace terrain {
// Only the fingerprinted standalone editor is eligible. No caller-supplied offsets or addresses.
bool Supported(const std::string& build, const std::string& sha);
struct Request {
    std::string document, revision, patch;
    bool edit = false;
    int boostSeconds = -1;
    bool scene = false;
    std::string sceneRevision;
    int brushId = 0;
    bool outputs = false, changeScene = false, editorFrame = false;
    int maxSize = 1280;
    bool filters = false;
    int groupIndex = -1, desiredState = 0;
    bool manualGroups = false;
};
// Called by the adapter on its existing UI timer, pause, disconnect and uninstall.
void Tick(HWND frame, bool stop = false);
// UI thread only. Payload and result are immutable across the UI/pipe boundary.
std::string Run(HWND frame, const std::string& escapedId, const Request& request);
}
