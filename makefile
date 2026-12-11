VERBOSE ?= /home/thetrung/Documents/verbose-lang/verbose
STD_INC ?= /home/thetrung/Documents/verbose-lang/std
HTTP_INC ?= /home/thetrung/Documents/verbose-http/src

INCS := -I $(STD_INC) -I $(HTTP_INC) -I src

.PHONY: test build clean

test:
	$(VERBOSE) test tests/test_basalt_serve.vb $(INCS)

build:
	$(VERBOSE) src/main.vb $(INCS) --no-run -o verbose-basalt.tmp
	mv -f verbose-basalt.tmp verbose-basalt

clean:
	rm -f verbose-basalt *.ll *.o