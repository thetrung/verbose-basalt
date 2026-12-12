VERBOSE ?= /home/thetrung/Documents/verbose-lang/verbose
STD_INC ?= /home/thetrung/Documents/verbose-lang/std
HTTP_INC ?= /home/thetrung/Documents/verbose-http/src

INCS := -I $(STD_INC) -I $(HTTP_INC) -I src

MOCK := tests/mock/mock_engine

.PHONY: test build clean

test: $(MOCK)
	$(VERBOSE) test tests/ $(INCS)

# The mock engine binary the suite drives (protocol stand-in, no GPU).
$(MOCK): tests/mock/mock_engine.vb
	$(VERBOSE) $< $(INCS) -o $@

build:
	$(VERBOSE) src/main.vb $(INCS) --no-run -o verbose-basalt.tmp
	mv -f verbose-basalt.tmp verbose-basalt

clean:
	rm -f verbose-basalt $(MOCK) *.ll *.o