# Builds AuraSenseCredentialProvider.dll with MinGW-w64 (Linux, macOS or MSYS2 on Windows).
# On Windows with MSVC you can instead build the same sources with:
#   cl /LD /EHsc /DUNICODE /D_UNICODE *.cpp resource.res /link /DEF:AuraSenseCredentialProvider.def secur32.lib credui.lib shlwapi.lib advapi32.lib ole32.lib uuid.lib user32.lib
PREFIX ?= x86_64-w64-mingw32-
CXX := $(PREFIX)g++
WINDRES := $(PREFIX)windres
OUT ?= ../../build/cp
CXXFLAGS = -std=c++17 -O2 -Wall -Wno-unknown-pragmas -DUNICODE -D_UNICODE -DWINVER=0x0A00 -D_WIN32_WINNT=0x0A00
LDFLAGS = -shared -static -static-libgcc -static-libstdc++ -Wl,--kill-at
LIBS = -lsecur32 -lcredui -lshlwapi -ladvapi32 -lole32 -luuid -luser32 -lkernel32

SRCS = dll.cpp provider.cpp link.cpp helpers.cpp
OBJS = $(SRCS:%.cpp=$(OUT)/%.o) $(OUT)/resource.o

all: $(OUT)/AuraSenseCredentialProvider.dll

$(OUT)/%.o: %.cpp common.h provider.h link.h
	@mkdir -p $(OUT)
	$(CXX) $(CXXFLAGS) -c $< -o $@

$(OUT)/resource.o: resource.rc tile.bmp
	@mkdir -p $(OUT)
	$(WINDRES) resource.rc -O coff -o $@

$(OUT)/AuraSenseCredentialProvider.dll: $(OBJS) AuraSenseCredentialProvider.def
	$(CXX) $(LDFLAGS) -o $@ $(OBJS) AuraSenseCredentialProvider.def $(LIBS)

clean:
	rm -rf $(OUT)
